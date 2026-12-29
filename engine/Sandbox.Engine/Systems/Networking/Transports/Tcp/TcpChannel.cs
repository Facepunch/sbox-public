using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;

namespace Sandbox.Network;


/// <summary>
/// A listen socket, one socket to many. We should really use this just dedicated servers imo.
/// </summary>
internal class TcpChannel : Connection
{
	[SkipHotload]
	internal readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();

	string _address = "Tcp";

	public override string Address => _address;

	public bool IsConnected => client?.Connected ?? false;

	bool _wasConnected;
	internal override bool IsConnectionLost => _wasConnected && !IsConnected;

	// Loopback only: a local instance joining the editor's session. Nothing to protect by pacing.
	internal override bool PacesFileUploads => false;

	async Task SocketLoop( CancellationToken token )
	{
		try
		{
			while ( client?.Connected != true )
			{
				await Task.Delay( 10, token );
				token.ThrowIfCancellationRequested();
			}

			_wasConnected = true;
			_address = client?.Client?.RemoteEndPoint?.ToString() ?? client?.Client?.LocalEndPoint?.ToString() ?? "Tcp";

			var stream = client.GetStream();

			_ = Task.Run( async () => await SendThread( token ), token );
			_ = Task.Run( async () => await FakeLagProcess( token ), token );

			var header = new byte[sizeof( int )];

			while ( !token.IsCancellationRequested )
			{
				await stream.ReadExactlyAsync( header.AsMemory( 0, header.Length ), token );

				var messageLength = BitConverter.ToInt32( header );
				if ( messageLength <= 0 || messageLength > 1 + MaxDecompressedByteSize )
				{
					Log.Warning( $"TcpChannel: Invalid message length {messageLength} from {Address}" );
					break;
				}

				var packet = new byte[messageLength];
				await stream.ReadExactlyAsync( packet.AsMemory( 0, packet.Length ), token );
				await incoming.Writer.WriteAsync( packet, token );
			}
		}
		catch ( OperationCanceledException )
		{
			// normal
		}
		catch ( System.IO.EndOfStreamException )
		{
			// The other end closed the connection: a player leaving, not an error
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"TcpChannel: {e.Message}" );
		}
		finally
		{
			client?.Close();
			client?.Dispose();
			client = null;
		}
	}

	// Socket cancellation registrations contain runtime-owned callbacks, not hotloaded game code.
	[SkipHotload]
	readonly CancellationTokenSource tokenSource;

	public bool IsValid => true;

	[SkipHotload]
	TcpClient client;

	public TcpChannel( TcpClient client )
	{
		this.client = client;
		client.ReceiveBufferSize = 1024 * 1024;
		client.SendBufferSize = 1024 * 1024;
		client.NoDelay = true;

		tokenSource = new();

		_ = Task.Run( () => SocketLoop( tokenSource.Token ), tokenSource.Token );
	}

	public TcpChannel( string host, int port )
	{
		client = new();
		client.ReceiveBufferSize = 1024 * 1024;
		client.SendBufferSize = 1024 * 1024;
		client.LingerState = new( true, 15 ); // 15 seconds is a long time, but we want reliability

		tokenSource = new();

		_ = Task.Run( () => ConnectAndRunAsync( host, port, tokenSource.Token ) );
	}

	~TcpChannel()
	{
		tokenSource?.Cancel();
	}

	[SkipHotload]
	Channel<NetPacket> sendChannel = Channel.CreateUnbounded<NetPacket>();

	private Queue<(byte[], RealTimeUntil)> fakeLagIncoming = new();
	private ConcurrentQueue<(NetPacket, RealTimeUntil)> fakeLagOutgoing = new();

	private async Task ConnectAndRunAsync( string host, int port, CancellationToken token )
	{
		try
		{
			await client.ConnectAsync( host, port );
			await SocketLoop( token );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"TcpChannel connect failed: {e.Message}" );
			client?.Close();
			client?.Dispose();
			client = null;
		}
	}

	private async Task FakeLagProcess( CancellationToken token )
	{
		try
		{
			while ( !token.IsCancellationRequested )
			{
				var processedPacket = false;

				if ( fakeLagOutgoing.TryPeek( out var o ) )
				{
					if ( o.Item2 )
					{
						if ( fakeLagOutgoing.TryDequeue( out _ ) )
						{
							processedPacket = true;
							await sendChannel.Writer.WriteAsync( o.Item1, token );
						}
					}
				}

				if ( !processedPacket ) // Maybe something will be ready later?
					await Task.Delay( 1, token );
			}
		}
		catch ( OperationCanceledException )
		{
			// normal
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	internal override void InternalSend( NetPacket packet, NetFlags flags )
	{
		if ( client?.Connected != true )
			return;

		if ( Networking.FakePacketLoss > 0 && !flags.HasFlag( NetFlags.Reliable ) )
		{
			var chance = Random.Shared.Next( 0, 100 );
			if ( chance <= Networking.FakePacketLoss )
				return;
		}

		// Ours until the send thread has written it
		packet.AddReference();

		if ( Networking.FakeLag > 0 )
		{
			fakeLagOutgoing.Enqueue( (packet, Networking.FakeLag / 1000f) );
			return;
		}

		if ( !sendChannel.Writer.TryWrite( packet ) )
			packet.Release();
	}

	/// <summary>
	/// Send the network data in a thread. This prevents the client from freezing
	/// up when running a client and server in the same process. In reality this only
	/// really happens in unit tests, but better safe than sorry.
	/// </summary>
	private async Task SendThread( CancellationToken token )
	{
		var header = new byte[sizeof( int )];

		try
		{
			while ( !token.IsCancellationRequested )
			{
				await sendChannel.Reader.WaitToReadAsync( token );

				if ( !sendChannel.Reader.TryRead( out var packet ) )
					continue;

				try
				{
					if ( client?.Connected != true )
						continue;

					var writeStream = client.GetStream();
					BitConverter.TryWriteBytes( header, packet.Length );
					await writeStream.WriteAsync( header, token );
					await writeStream.WriteAsync( packet.Memory, token );
					MessagesSent++;
				}
				catch ( System.IO.IOException )
				{
					continue;
				}
				finally
				{
					packet.Release();
				}
			}
		}
		catch ( OperationCanceledException )
		{
			// normal
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"TcpChannel: {e.Message}" );
		}
	}

	internal override void InternalClose( int closeCode, string closeReason )
	{
		tokenSource.Cancel();
		tokenSource.Dispose();
		GC.SuppressFinalize( this );
	}

	internal override void InternalRecv( NetworkSystem.MessageHandler handler )
	{
		// A message handler can synchronously close this channel (for example, reconnect).
		while ( !tokenSource.IsCancellationRequested && incoming.Reader.TryRead( out byte[] data ) )
		{
			if ( Networking.FakeLag > 0 || fakeLagIncoming.Count > 0 )
			{
				fakeLagIncoming.Enqueue( (data, Networking.FakeLag / 1000f) );
				continue;
			}

			OnRawPacketReceived( data, handler );
		}

		// Delayed packets must use the same tick thread and ordering as normal receives.
		while ( !tokenSource.IsCancellationRequested && fakeLagIncoming.TryPeek( out var packet ) && packet.Item2 )
		{
			fakeLagIncoming.Dequeue();
			OnRawPacketReceived( packet.Item1, handler );
		}
	}
}
