using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Sandbox.Network;

internal readonly record struct IncomingSteamMessage( HSteamNetConnection Connection, ulong SteamId, NetPacket Packet, double Arrived )
{
	/// <summary>
	/// Reads this tick's batches from a Steam channel, connection or poll group.
	/// </summary>
	internal static unsafe int Receive<T>( ChannelWriter<IncomingSteamMessage> writer, T source, Func<T, nint, int, int> receiveBatch )
	{
		var batch = stackalloc nint[Networking.ReceiveBatchSize];
		int limit = Networking.ReceiveBatchSizePerTick;
		int total = 0;

		do
		{
			int count = receiveBatch( source, (nint)batch, Networking.ReceiveBatchSize );
			if ( count <= 0 )
				break;

			EnqueueBatch( writer, batch, count );
			total += count;
		} while ( limit <= 0 || total < limit );

		return total;
	}

	/// <summary>
	/// Copies the received payloads into the queue and releases the native batch.
	/// </summary>
	internal static unsafe void EnqueueBatch( ChannelWriter<IncomingSteamMessage> writer, nint* messages, int count )
	{
		var now = RealTime.NowDouble;

		try
		{
			for ( int i = 0; i < count; i++ )
			{
				var data = SteamNative.NetworkingMessages.GetMessageData( messages[i], out var size, out var connection, out var steamId );
				var packet = NetPacket.Rent( size );
				new ReadOnlySpan<byte>( (void*)data, size ).CopyTo( packet.Buffer );

				if ( !writer.TryWrite( new( connection, steamId, packet, now ) ) )
					packet.Release();
			}
		}
		finally
		{
			SteamNative.NetworkingMessages.ReleaseMessages( (nint)messages, count );
		}
	}

	/// <summary>
	/// Releases the queued packet after delivery, including when its connection has already closed.
	/// </summary>
	internal void Dispatch( Connection connection, NetworkSystem.MessageHandler handler )
	{
		try
		{
			connection?.OnRawPacketReceived( Packet.Span, handler, Arrived );
		}
		finally
		{
			Packet.Release();
		}
	}

	/// <summary>
	/// Stops accepting packets and releases any still waiting for delivery.
	/// </summary>
	internal static void Close( Channel<IncomingSteamMessage> channel )
	{
		channel.Writer.TryComplete();
		while ( channel.Reader.TryRead( out var message ) )
			message.Packet.Release();
	}
}

internal struct OutgoingSteamMessage
{
	public HSteamNetConnection Connection { get; set; }
	public NetPacket Packet { get; set; }
	/// <summary>
	/// Delivery options for this packet.
	/// </summary>
	public NetFlags Flags { get; set; }

	/// <summary>
	/// Holds a reference until the network thread copies the packet to Steam.
	/// </summary>
	internal static void Enqueue( ChannelWriter<OutgoingSteamMessage> writer, HSteamNetConnection connection, NetPacket packet, NetFlags flags )
	{
		packet.AddReference();
		if ( !writer.TryWrite( new() { Connection = connection, Packet = packet, Flags = flags } ) )
			packet.Release();
	}

	/// <summary>
	/// A message Steam wouldn't queue. Noted on the network thread, logged on the main one, which knows whose it was.
	/// </summary>
	internal readonly record struct Refused( HSteamNetConnection Connection, SteamApi.Result Result, int Size, bool Reliable )
	{
		internal void Report( string to )
		{
			var why = Result == SteamApi.Result.LimitExceeded ? ", the send buffer is full" : "";
			Log.Error( $"Steam refused a {(Reliable ? "reliable" : "unreliable")} message of {Size} bytes to {to}: {Result}{why}" );
		}
	}

	/// <summary>
	/// Sends the queued packets in batches, up to the per-tick send limit. What Steam refuses goes in <paramref name="refused"/>.
	/// </summary>
	internal static unsafe int SendQueued( ChannelReader<OutgoingSteamMessage> reader, ConcurrentQueue<Refused> refused )
	{
		if ( !reader.TryRead( out var message ) )
			return 0;

		const int batchSize = 256;
		var batch = stackalloc nint[batchSize];
		var results = stackalloc long[batchSize];
		var sizes = stackalloc int[batchSize];
		int count = 0;
		int sent = 0;
		int limit = Networking.MaxOutgoingMessagesPerTick;

		do
		{
			var native = message.AllocateMessage();
			var size = message.Packet.Length;
			message.Packet.Release();
			if ( native == 0 )
				continue;

			// Steam can't tell a reliable message from another once it's refused, so the sign carries it
			sizes[count] = message.Flags.HasFlag( NetFlags.Reliable ) ? size : -size;
			batch[count++] = native;
			sent++;
			if ( count == batchSize )
			{
				SendBatch( batch, results, sizes, count, refused );
				count = 0;
			}
		} while ( (limit <= 0 || sent < limit) && reader.TryRead( out message ) );

		if ( count > 0 )
			SendBatch( batch, results, sizes, count, refused );

		return sent;
	}

	static unsafe void SendBatch( nint* batch, long* results, int* sizes, int count, ConcurrentQueue<Refused> refused )
	{
		// Sending frees the messages, so note who they were for first
		var connections = stackalloc HSteamNetConnection[count];
		for ( int i = 0; i < count; i++ )
		{
			SteamNative.NetworkingMessages.GetMessageData( batch[i], out _, out connections[i], out _ );
			results[i] = 0;
		}

		SteamNative.NetworkingSockets.SendMessages( (nint)batch, count, (nint)results );

		uint noted = 0;
		uint notedUnreliable = 0;

		for ( int i = 0; i < count; i++ )
		{
			// Sends to a connection that has just closed are refused as a matter of course
			var result = (SteamApi.Result)(-results[i]);
			if ( results[i] >= 0 || result is SteamApi.Result.NoConnection or SteamApi.Result.InvalidState )
				continue;

			// A full send buffer refuses everything after it too, one of each kind a batch says it
			var reliable = sizes[i] > 0;
			if ( connections[i].Id == (reliable ? noted : notedUnreliable) )
				continue;

			if ( reliable ) noted = connections[i].Id;
			else notedUnreliable = connections[i].Id;

			refused.Enqueue( new( connections[i], result, Math.Abs( sizes[i] ), reliable ) );
		}
	}

	/// <summary>
	/// Releases queued send references when the socket closes.
	/// </summary>
	internal static void Close( Channel<OutgoingSteamMessage> channel )
	{
		channel.Writer.TryComplete();
		while ( channel.Reader.TryRead( out var message ) )
			message.Packet.Release();
	}

	/// <summary>
	/// Copies the packet into a Steam-owned message for sending.
	/// </summary>
	internal nint AllocateMessage()
	{
		return SteamNative.NetworkingUtils.AllocateMessage( Connection, Packet.Span, Flags );
	}
}
