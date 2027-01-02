
using Sandbox.Network;
using System.Diagnostics;
using System.Threading;

namespace Sandbox;

public abstract partial class Connection
{
	readonly Dictionary<Guid, Action<object>> _responseWaiters = new();

	/// <summary>
	/// Send a message to this connection, wait for a response
	/// </summary>
	public Task<object> SendRequest<T>( T t ) => SendRequest( t, default );

	internal async Task<object> SendRequest<T>( T t, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		Assert.NotNull( System );

		var requestId = Guid.NewGuid();
		var response = new TaskCompletionSource<object>();
		_responseWaiters[requestId] = response.SetResult;
		try
		{
			var msg = ByteStream.Create( 256 );
			try
			{
				msg.Write( InternalMessageType.Request );
				msg.Write( requestId );
				msg.Write( InternalMessageType.Packed );
				System.Serialize( t, ref msg );
				SendStream( msg );
			}
			finally
			{
				msg.Dispose();
			}

			return await response.Task.WaitAsync( token );
		}
		finally
		{
			_responseWaiters.Remove( requestId );
		}
	}

	static void WriteResponseHeader( ref ByteStream stream, Guid requestId )
	{
		stream.Write( InternalMessageType.Response );
		stream.Write( requestId );
		stream.Write( InternalMessageType.Packed );
	}

	/// <summary>
	/// Send a response message to this connection.
	/// </summary>
	public void SendResponse<T>( Guid requestId, T t )
	{
		Assert.NotNull( System );

		var msg = ByteStream.Create( 256 );
		WriteResponseHeader( ref msg, requestId );

		System.Serialize( t, ref msg );
		SendStream( msg );

		msg.Dispose();
	}

	internal int PendingFileRequests;

	/// <summary>
	/// Whether file replies to this connection count against net_server_download_rate.
	/// </summary>
	internal virtual bool PacesFileUploads => true;

	/// <summary>
	/// Per-connection upload rate limit in bytes/s, or 0 when only the server-wide limit applies.
	/// </summary>
	internal virtual int FileUploadRateBytes => 0;

	NetworkSystem.FileUploadPacer fileUploadPacer;

	// Pace against both the combined server limit and this connection's applied send rate.
	// Neither budget is charged while either still has pending debt.
	internal double FileUploadDelay( double now, int bytes )
	{
		var globalWait = System?.FileUploadWait( now ) ?? 0;
		var connectionRate = FileUploadRateBytes;
		var connectionWait = fileUploadPacer.WaitTime( now, connectionRate );
		var wait = Math.Max( globalWait, connectionWait );
		if ( wait > 0 ) return wait;

		System?.ChargeFileUpload( now, bytes );
		fileUploadPacer.Charge( now, bytes, connectionRate );
		return 0;
	}

	// Wait before reading the file, outside the reliable send queue.
	internal async Task<bool> WaitForFileUpload( int bytes )
	{
		var handshake = HandshakeId;
		while ( !sendsClosed && HandshakeId == handshake )
		{
			if ( !PacesFileUploads ) return true;
			var now = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
			var delay = FileUploadDelay( now, bytes );
			if ( delay <= 0 ) return true;
			var milliseconds = (int)Math.Clamp( Math.Ceiling( delay * 1000 ), 1, 1000 );
			try { await Task.Delay( milliseconds, (sendCancellation ??= new()).Token ); }
			catch ( OperationCanceledException ) { return false; }
		}
		return false;
	}

	internal async Task SendFileResponse( Guid requestId, byte[] data )
	{
		if ( sendsClosed ) return;
		var handshake = HandshakeId;
		NetPacket packet = null;
		byte[][] chunks = null;
		try
		{
			await Task.Run( () =>
			{
				var serializer = new BytePack();
				var stream = ByteStream.Create( data.Length + 64 );
				try
				{
					WriteResponseHeader( ref stream, requestId );
					serializer.SerializeTo( ref stream, data );
					packet = EncodePacket( stream );
					if ( packet.Length > MaxChunkSize ) chunks = CreatePackets( packet.Span, NetFlags.Reliable );
				}
				finally
				{
					serializer.Dispose();
					stream.Dispose();
				}
			} );
			if ( HandshakeId == handshake ) Send( packet, NetFlags.Reliable, ref chunks );
		}
		finally
		{
			packet?.Release();
		}
	}

	internal bool IsAwaitingResponse( Guid requestId ) => _responseWaiters.ContainsKey( requestId );

	/// <summary>
	/// A response to a message has arrived, route it to the correct async function
	/// </summary>
	internal void OnResponse( Guid responseTo, object obj )
	{
		if ( !_responseWaiters.Remove( responseTo, out var waiter ) )
		{
			return;
		}

		try
		{
			waiter( obj );
		}
		catch ( Exception e )
		{
			Log.Warning( e );
		}
	}
}
