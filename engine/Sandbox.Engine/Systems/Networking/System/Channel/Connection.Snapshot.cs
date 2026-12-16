using Sandbox.Network;
using System.Threading;

namespace Sandbox;

public abstract partial class Connection
{
	// Owned and drained by the main thread. Workers never access the connection or transport.
	readonly Queue<(Task<byte[][]> Packets, NetFlags Flags, bool PreparedSnapshot, string WireName)> pendingSends = new();
	bool sendsClosed;
	CancellationTokenSource sendCancellation;
	internal bool HasPendingSends => pendingSends.Count > 0;
	internal SnapshotBaseline JoinBaseline { get; set; }

	internal void SendSnapshot<T>( SnapshotCapture capture, Func<SnapshotMsg, T> envelope, NetFlags flags )
	{
		if ( sendsClosed )
		{
			return;
		}
		if ( RoutesThroughHost && !HasPendingSends )
		{
			SendMessage( envelope( capture.Materialize() ), flags );
			return;
		}

		var serializer = System.TypeLibrary.CreateDetachedSerializer( typeof( T ), typeof( SnapshotMsg ),
			typeof( SnapshotMsg.GameObjectSystemData ), typeof( ObjectCreateMsg ) );
		var cancellation = (sendCancellation ??= new()).Token;
		var logAs = Diagnostics.DevTools.NetworkLog.LogsMessages ? Diagnostics.DevTools.NetworkLog.PeerName( this ) : null;
		var wireName = Profiler.RecordsNetwork || NetworkDebugSystem.Collects ? typeof( T ).Name : null;
		QueueSend( Task.Run( () =>
		{
			try
			{
				cancellation.ThrowIfCancellationRequested();
				var packets = capture.Encode( serializer, envelope, flags );
				if ( logAs is not null ) Diagnostics.DevTools.NetworkLog.Message( Diagnostics.DevTools.NetworkLog.Kind.Snapshot, "SceneSnapshot", packets[0].Length, true, logAs );
				return packets;
			}
			finally
			{
				serializer.Dispose();
			}
		} ), flags, preparedSnapshot: true, wireName );
	}

	internal void QueueSend( Task<byte[][]> packets, NetFlags flags, bool preparedSnapshot = false, string wireName = null )
	{
		// Observe failures even when the connection closes before the job completes.
		_ = packets.ContinueWith( t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted );
		if ( !sendsClosed )
		{
			pendingSends.Enqueue( (packets, flags, preparedSnapshot, wireName) );
		}
	}

	internal void FlushPendingSends()
	{
		CheckDirectRouteBarrier();

		while ( pendingSends.TryPeek( out var pending ) && pending.Packets.IsCompleted )
		{
			pendingSends.Dequeue();
			if ( !pending.Packets.IsCompletedSuccessfully )
			{
				Log.Warning( pending.Packets.Exception, "Snapshot encoding failed" );
				Close( 0, "Snapshot encoding failed" );
				return;
			}
			var prepared = pending.Packets.Result;
			if ( pending.PreparedSnapshot )
			{
				if ( RoutesThroughHost )
				{
					System?.SendMulticast( [Id], Decode( prepared[0] ), pending.Flags, counted: true );
					continue;
				}

				// Counted here, as it goes, like everything else sent: its size before encoding is in its header
				var message = prepared[0];
				if ( pending.WireName is not null )
					NetworkDebugSystem.TrackWire( pending.WireName, message.Length, outbound: true,
						decoded: message[0] == FlagRaw ? message.Length - 1 : BitConverter.ToInt32( message, 1 ) );

				// The worker kept the complete message at index zero and prepared its chunks afterwards.
				for ( var i = prepared.Length > 1 ? 1 : 0; i < prepared.Length; i++ )
				{
					var packet = NetPacket.Wrap( prepared[i] );
					InternalSend( packet, pending.Flags );
					packet.Release();
				}
				continue;
			}

			foreach ( var data in prepared )
			{
				if ( RoutesThroughHost )
				{
					System?.SendMulticast( [Id], Decode( data ), pending.Flags, counted: true );
					continue;
				}

				foreach ( var chunk in CreatePackets( data, pending.Flags ) )
				{
					var packet = NetPacket.Wrap( chunk );
					InternalSend( packet, pending.Flags );
					packet.Release();
				}
			}
		}
	}

	internal static byte[][] CreatePackets( ReadOnlySpan<byte> encoded, NetFlags flags )
	{
		if ( (flags & NetFlags.Reliable) == 0 || encoded.Length <= MaxChunkSize )
		{
			return [encoded.ToArray()];
		}

		var count = (encoded.Length + MaxChunkSize - 1) / MaxChunkSize;
		var packets = new byte[count][];
		for ( int i = 0; i < count; i++ )
		{
			var offset = i * MaxChunkSize;
			packets[i] = BuildChunkPacket( encoded.Slice( offset, Math.Min( MaxChunkSize, encoded.Length - offset ) ), i, count );
		}
		return packets;
	}
}
