using Sandbox.Engine;
using Sandbox.Hashing;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox.Network;

/// <summary>
/// Sends the synced state of networked objects to connections as deltas, and applies the deltas others send us.
/// <para>
/// Sending: every value change is numbered (<see cref="LocalSnapshotState.Entry.Change"/>). For each connection and
/// object we keep, per entry, the newest change it acknowledged and the newest one on its way, so deciding what a
/// connection needs is a comparison. Values that aren't acknowledged within about a round trip go again.
/// </para>
/// <para>
/// Snapshots carry when the sender took them, so receivers interpolate on the sender's timeline rather than by when
/// packets happened to arrive.
/// </para>
/// </summary>
internal class DeltaSnapshotSystem
{
	private static readonly GuidUlongComparer GuidComparer = new();

	/// <summary>
	/// How many seconds we wait for a snapshot acknowledgement before sending the values again, until we know the
	/// connection's round trip time.
	/// </summary>
	private const float DefaultResendTime = 0.25f;

	private GameNetworkSystem System { get; set; }

	public DeltaSnapshotSystem( GameNetworkSystem system )
	{
		System = system;
	}

	internal class GuidUlongComparer : IEqualityComparer<Guid>
	{
		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public bool Equals( Guid x, Guid y ) => x == y;

		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public int GetHashCode( Guid guid )
		{
			var span = MemoryMarshal.Cast<Guid, long>( MemoryMarshal.CreateSpan( ref guid, 1 ) );
			return (int)(span[0] ^ span[1]);
		}
	}

	/// <summary>
	/// What one connection has of one object, by <see cref="LocalSnapshotState.Entry.Index"/>.
	/// </summary>
	internal sealed class ObjectState
	{
		public LocalSnapshotState Local;
		public int ClearGeneration;

		/// <summary>
		/// Unique number of this start, acknowledgements of sends from before a reset no longer count.
		/// </summary>
		public int Resets;

		static int NextReset;

		public long[] Acked = [];
		public long[] Sent = [];
		public float[] SentAt = [];

		/// <summary>
		/// The <see cref="LocalSnapshotState.LastChange"/> at which every entry was acknowledged.
		/// </summary>
		public long CleanAt = -1;

		/// <summary>
		/// They acknowledged a snapshot of it, so they know its number and we can leave its id out.
		/// </summary>
		public bool IdKnown;

		/// <summary>
		/// By <see cref="LocalSnapshotState.Entry.Index"/>, the newest value they acknowledged there. While the entry it
		/// was of is still there, we can send the index alone.
		/// </summary>
		public KnownSlot[] KnownSlots = [];

		public bool KnowsSlot( LocalSnapshotState.Entry entry ) => KnownSlots[entry.Index] is var known && known.Slot == entry.Slot && known.Change >= entry.Added;

		/// <summary>
		/// When the receiver started turning our snapshots of this away, or -1.
		/// </summary>
		public float RejectedSince = -1;

		/// <summary>
		/// Ownership sent again since, see <see cref="OnRejected"/>.
		/// </summary>
		public int OwnershipResent;

		/// <summary>
		/// They may not have what they acknowledged. Acknowledgements still on their way are of it too, so they no
		/// longer count either.
		/// </summary>
		public void ForgetAcks()
		{
			Resets = ++NextReset;
			CleanAt = -1;
			Array.Clear( Acked );
		}

		public void Reset( LocalSnapshotState local )
		{
			Local = local;
			ClearGeneration = local.ClearGeneration;
			Resets = ++NextReset;
			CleanAt = -1;
			IdKnown = false;
			Array.Clear( KnownSlots );
			RejectedSince = -1;
			OwnershipResent = 0;
			Array.Clear( Acked );
			Array.Clear( Sent );
		}

		public void EnsureSize( int count )
		{
			if ( Acked.Length >= count )
				return;

			var size = Math.Max( count, Math.Max( 8, Acked.Length * 2 ) );
			Array.Resize( ref Acked, size );
			Array.Resize( ref Sent, size );
			Array.Resize( ref SentAt, size );
			Array.Resize( ref KnownSlots, size );
		}
	}

	/// <summary>
	/// A value we sent, applied to <see cref="ObjectState.Acked"/> when its packet is acknowledged. No references,
	/// thousands are in flight.
	/// </summary>
	internal readonly record struct SentValue( int NetIndex, int Resets, int Index, int Slot, long Change, uint SnapshotId, ushort Version );

	/// <summary>
	/// A slot a receiver has for an entry index, from a value with this <see cref="LocalSnapshotState.Entry.Change"/>.
	/// </summary>
	internal readonly record struct KnownSlot( int Slot, long Change );

	internal sealed class SentPacket
	{
		public readonly List<SentValue> Values;
		public float SentTime;

		// By capacity in powers of two, so a packet is rented big enough and its list never grows
		static readonly Stack<SentPacket>[] Pools = Enumerable.Range( 0, 32 ).Select( _ => new Stack<SentPacket>() ).ToArray();

		SentPacket( int capacity ) => Values = new( capacity );

		/// <summary>
		/// A packet with room for <paramref name="count"/> values.
		/// </summary>
		public static SentPacket Rent( float time, int count )
		{
			var size = (int)BitOperations.RoundUpToPowerOf2( (uint)Math.Max( count, 1 ) );
			var packet = Pools[BitOperations.Log2( (uint)size )].TryPop( out var p ) ? p : new SentPacket( size );
			packet.SentTime = time;
			return packet;
		}

		public void Return()
		{
			Values.Clear();
			Pools[BitOperations.Log2( (uint)Values.Capacity )].Push( this );
		}
	}

	/// <summary>
	/// What another connection's number for an object stands for: which use of it, the object, and the slots of its
	/// entry indices.
	/// </summary>
	internal sealed class RemoteObject
	{
		public Guid Id;
		public byte Generation;
		public readonly Dictionary<int, (int Slot, uint SnapshotId)> Slots = new();

		// Far more than any object has, it only stops a bad packet growing the table
		const int MaxEntries = 1 << 16;

		public void SetSlot( int index, int slot, uint snapshotId )
		{
			if ( (uint)index >= MaxEntries )
				throw new System.IO.InvalidDataException( $"Snapshot entry index {index}" );

			// A late packet can name the slot the index had before
			if ( Slots.TryGetValue( index, out var known ) && RemoteSnapshotState.IsNewer( known.SnapshotId, snapshotId ) )
				return;

			Slots[index] = (slot, snapshotId);
		}
	}

	internal class ConnectionData
	{
		public Dictionary<ushort, SentPacket> SentClusters { get; } = new();
		public Dictionary<(Guid Object, uint SnapshotId), SentPacket> SentSnapshots { get; } = new();
		public Dictionary<Guid, RemoteSnapshotState> RemoteSnapshotStates { get; set; } = new( GuidComparer );
		public Connection Connection { get; private set; }

		/// <summary>
		/// By <see cref="LocalSnapshotState.NetIndex"/>.
		/// </summary>
		public ObjectState[] Objects = new ObjectState[64];
		private const int MaxReusableObjectStates = 128;
		private const int MaxReusableEntryCapacity = 16;
		private readonly Stack<ObjectState> _reusableObjectStates = new();

		public ConnectionData( Connection connection )
		{
			Connection = connection;
		}

		// Smoothed round trip time and its variation, like TCP
		float _roundTrip = -1;
		float _roundTripVariation;

		/// <summary>
		/// How long to wait for an acknowledgement before sending values again.
		/// </summary>
		public float ResendTime { get; private set; } = DefaultResendTime;

		public void AddRoundTrip( float sample, float minimum )
		{
			if ( _roundTrip < 0 )
			{
				_roundTrip = sample;
				_roundTripVariation = sample / 2;
			}
			else
			{
				_roundTripVariation = 0.75f * _roundTripVariation + 0.25f * MathF.Abs( _roundTrip - sample );
				_roundTrip = 0.875f * _roundTrip + 0.125f * sample;
			}

			ResendTime = MathF.Max( minimum, _roundTrip + 4 * _roundTripVariation );
		}

		internal readonly SnapshotClock Clock = new();

		/// <summary>
		/// The objects their numbers stand for, see <see cref="WriteObject"/>.
		/// </summary>
		public Dictionary<int, RemoteObject> RemoteObjects = new();
		readonly Dictionary<Guid, int> _remoteNumbers = new();

		public RemoteObject SetRemoteObject( int index, byte generation, Guid id )
		{
			// One number per object, so naming it under many can't grow the table
			if ( _remoteNumbers.TryGetValue( id, out var previous ) && previous != index )
				RemoteObjects.Remove( previous );

			if ( !RemoteObjects.TryGetValue( index, out var remote ) )
				RemoteObjects[index] = remote = new RemoteObject();

			if ( remote.Id != id || remote.Generation != generation )
			{
				if ( _remoteNumbers.TryGetValue( remote.Id, out var number ) && number == index )
					_remoteNumbers.Remove( remote.Id );

				remote.Id = id;
				remote.Generation = generation;
				remote.Slots.Clear();
			}

			_remoteNumbers[id] = index;
			return remote;
		}

		void RemoveRemoteObject( Guid id )
		{
			if ( _remoteNumbers.Remove( id, out var number ) )
				RemoteObjects.Remove( number );
		}

		public RemoteObject GetRemoteObject( int index, byte generation )
		{
			return RemoteObjects.TryGetValue( index, out var remote ) && remote.Generation == generation ? remote : null;
		}

		/// <summary>
		/// Acknowledgements of clusters this connection sent us, sent back together once incoming messages are handled.
		/// </summary>
		public byte[] PendingAcks = new byte[64];
		public int PendingAckLength;
		public int PendingAckCount;

		public void AddPendingAck( ushort clusterId, HashSet<uint> invalid )
		{
			var size = 4 + invalid.Count * 4;

			if ( PendingAckLength + size > PendingAcks.Length )
				Array.Resize( ref PendingAcks, Math.Max( PendingAckLength + size, PendingAcks.Length * 2 ) );

			var span = PendingAcks.AsSpan( PendingAckLength );
			BinaryPrimitives.WriteUInt16LittleEndian( span, clusterId );
			BinaryPrimitives.WriteUInt16LittleEndian( span[2..], (ushort)invalid.Count );

			var offset = 4;
			foreach ( var id in invalid )
			{
				BinaryPrimitives.WriteUInt32LittleEndian( span[offset..], id );
				offset += 4;
			}

			PendingAckLength += size;
			PendingAckCount++;
		}

		public ObjectState Get( LocalSnapshotState local )
		{
			var index = local.NetIndex;

			if ( index >= Objects.Length )
				Array.Resize( ref Objects, Math.Max( index + 1, Objects.Length * 2 ) );

			var state = Objects[index] ??= _reusableObjectStates.TryPop( out var recycled ) ? recycled : new ObjectState();

			if ( state.Local != local || state.ClearGeneration != local.ClearGeneration )
				state.Reset( local );

			state.EnsureSize( local.IndexCount );
			return state;
		}

		internal void ReleaseObjectState( int index, bool canReuse )
		{
			if ( index >= Objects.Length || Objects[index] is not { } state )
				return;

			Objects[index] = null;
			if ( !canReuse || state.Acked.Length > MaxReusableEntryCapacity || _reusableObjectStates.Count >= MaxReusableObjectStates )
				return;

			state.Local = null;
			_reusableObjectStates.Push( state );
		}

		/// <summary>
		/// Clean up any data about a removed networked object.
		/// </summary>
		public void RemoveObject( Guid id )
		{
			RemoteSnapshotStates.Remove( id );
			RemoveRemoteObject( id );
		}

		/// <summary>
		/// How long we keep what we sent waiting for an acknowledgement.
		/// </summary>
		private const float MaxAckWait = 5f;

		private float _nextPruneTime;

		/// <summary>
		/// Clear this connection and clean up.
		/// </summary>
		public void Clear()
		{
			RemoteSnapshotStates.Clear();
			RemoteObjects.Clear();
			_remoteNumbers.Clear();
			PendingAckLength = 0;
			PendingAckCount = 0;

			foreach ( var sent in SentSnapshots.Values )
				sent.Return();

			foreach ( var sent in SentClusters.Values )
				sent.Return();

			SentSnapshots.Clear();
			SentClusters.Clear();
			Array.Clear( Objects );
			_reusableObjectStates.Clear();
		}

		/// <summary>
		/// Tick the connection and clear any out-of-date data.
		/// </summary>
		public void Tick( float time )
		{
			if ( time < _nextPruneTime )
				return;

			foreach ( var (id, sent) in SentClusters )
			{
				if ( time - sent.SentTime <= MaxAckWait )
					continue;

				SentClusters.Remove( id );
				sent.Return();
			}

			foreach ( var (key, sent) in SentSnapshots )
			{
				if ( time - sent.SentTime <= MaxAckWait )
					continue;

				SentSnapshots.Remove( key );
				sent.Return();
			}

			_nextPruneTime = time + 1f;
		}
	}

	private Dictionary<Guid, ConnectionData> Connections { get; set; } = new( GuidComparer );
	private Dictionary<Guid, uint> LastSentSnapshotIds { get; set; } = new( GuidComparer );
	internal float Time { get; set; }

	/// <summary>
	/// Objects by <see cref="LocalSnapshotState.NetIndex"/>.
	/// </summary>
	private readonly List<LocalSnapshotState> _netObjects = new();
	private readonly Queue<(int Index, float FreedAt)> _freeNetIndices = new();

	/// <summary>
	/// Bumped each time a <see cref="LocalSnapshotState.NetIndex"/> is given out, kept across resets, so a receiver
	/// never takes a late packet about a number's last object for its new one. Numbers wait
	/// <see cref="NetIndexReuseDelay"/> before they're given out again, so it wraps after minutes or 256 resets.
	/// </summary>
	private byte[] _netIndexGenerations = new byte[64];

	const float NetIndexReuseDelay = 1;

	internal delegate void SendHandler( Connection target, InternalMessageType type, ReadOnlySpan<byte> data, NetFlags flags );

	/// <summary>
	/// Tests replace the transport and the scene lookup so the snapshot system runs without an engine.
	/// </summary>
	internal SendHandler SendOverride { get; set; }

	/// <inheritdoc cref="SendOverride"/>
	internal Func<Guid, IDeltaSnapshot> FindSnapshotterOverride { get; set; }

	private void SendMessage( Connection target, InternalMessageType type, ReadOnlySpan<byte> data, NetFlags flags )
	{
		if ( SendOverride is not null )
		{
			SendOverride( target, type, data, flags );
			return;
		}

		System.Send( target, type, data, flags );
	}

	private IDeltaSnapshot FindSnapshotter( Scene scene, Guid objectId )
	{
		if ( FindSnapshotterOverride is not null )
			return FindSnapshotterOverride( objectId );

		IDeltaSnapshot snapshotter = scene.Directory.FindSystemByGuid( objectId );

		if ( snapshotter is null )
		{
			var go = scene.Directory.FindByGuid( objectId );
			if ( go.IsValid() )
				snapshotter = go._net;
		}

		return snapshotter;
	}

	/// <summary>
	/// Remove a connection from the snapshot system.
	/// </summary>
	public void RemoveConnection( Connection target )
	{
		if ( Connections.Remove( target.Id, out var data ) )
		{
			data.Clear();
			_connectionSet++;
		}
	}

	/// <summary>
	/// Reset all connection data for the snapshot system. This might happen when a hotload
	/// occurs, or the host changes.
	/// </summary>
	internal void Reset()
	{
		// Snapshot ids keep counting: a peer that hasn't reset yet ignores values from ids older than it has seen
		foreach ( var connection in Connections.Values )
		{
			connection.Clear();
		}

		Connections.Clear();
		_connectionSet++;

		foreach ( var local in _netObjects )
		{
			if ( local is null ) continue;
			local.NetIndex = -1;
			local.AckedByConnections = -1;
		}

		_netObjects.Clear();
		_freeNetIndices.Clear();
	}

	/// <summary>
	/// Locally clear any stored snapshot information about a networked object.
	/// </summary>
	internal void ClearNetworkObject( NetworkObject nwo ) => ClearObject( nwo.Id, nwo.LocalSnapshotState );

	internal void ClearObject( Guid id, LocalSnapshotState local )
	{
		foreach ( var c in Connections.Values )
		{
			c.RemoveObject( id );
		}

		// Snapshot ids keep counting: a peer that didn't clear it too ignores values from ids older than it has seen
		ReleaseNetIndex( local );
	}

	/// <summary>
	/// The object is gone here, and with it peers' copies, so its snapshot ids can start over.
	/// </summary>
	internal void RemoveNetworkObject( NetworkObject nwo )
	{
		ClearNetworkObject( nwo );
		LastSentSnapshotIds.Remove( nwo.Id );
	}

	/// <summary>
	/// Forget what <paramref name="target"/> has of this object, so everything is sent to it again.
	/// </summary>
	internal void ForgetObject( LocalSnapshotState local, Connection target )
	{
		var index = local.NetIndex;
		if ( index < 0 || !Connections.TryGetValue( target.Id, out var data ) || index >= data.Objects.Length )
			return;

		if ( data.Objects[index] is { } state && state.Local == local )
			state.Reset( local );

		local.AckedByConnections = -1;
	}

	void AssignNetIndex( LocalSnapshotState local )
	{
		if ( local.NetIndex >= 0 )
			return;

		int index;

		if ( _freeNetIndices.TryPeek( out var free ) && Time - free.FreedAt >= NetIndexReuseDelay )
		{
			index = _freeNetIndices.Dequeue().Index;
			_netObjects[index] = local;
		}
		else
		{
			index = _netObjects.Count;
			_netObjects.Add( local );
		}

		if ( index >= _netIndexGenerations.Length )
			Array.Resize( ref _netIndexGenerations, Math.Max( index + 1, _netIndexGenerations.Length * 2 ) );

		_netIndexGenerations[index]++;
		local.NetIndex = index;
	}

	void ReleaseNetIndex( LocalSnapshotState local )
	{
		var index = local.NetIndex;
		if ( index < 0 || index >= _netObjects.Count || _netObjects[index] != local )
			return;

		// A cluster being encoded may still hold a reference to the released state.
		var canReuse = _clusterObjects.Count == 0;
		foreach ( var connection in Connections.Values )
			connection.ReleaseObjectState( index, canReuse );

		_netObjects[index] = null;
		_freeNetIndices.Enqueue( (index, Time) );
		local.NetIndex = -1;
		local.AckedByConnections = -1;
	}

	/// <summary>
	/// Packets sent to all connections that are still waiting for an acknowledgement.
	/// </summary>
	internal int AwaitingAckCount => Connections.Values.Sum( c => c.SentClusters.Count + c.SentSnapshots.Count );

	internal ConnectionData GetConnection( Connection connection )
	{
		if ( !Connections.TryGetValue( connection.Id, out var data ) )
		{
			data = Connections[connection.Id] = new( connection );

			// Starts with nothing, objects everyone else has need sending to it
			_connectionSet++;
		}

		return data;
	}

	private readonly List<LocalSnapshotState.Entry> _sendWithChanges = new();

	/// <summary>
	/// Collect the entries of <paramref name="local"/> that <paramref name="state"/> doesn't have and that aren't
	/// on their way. Returns whether everything is acknowledged.
	/// </summary>
	bool CollectNeeded( LocalSnapshotState local, ObjectState state, List<LocalSnapshotState.Entry> needed, bool all, float resendTime )
	{
		var acknowledged = true;
		var changes = local.ChangeByIndex.AsSpan( 0, local.IndexCount );
		var acked = state.Acked;

		for ( var index = 0; index < changes.Length; index++ )
		{
			var change = changes[index];

			// Unused index, or they have it
			if ( change == 0 || (!all && change <= acked[index]) )
				continue;

			acknowledged = false;

			if ( !all && state.Sent[index] == change && Time - state.SentAt[index] <= resendTime )
			{
				if ( local.EntryByIndex[index].SendWithChanges )
					_sendWithChanges.Add( local.EntryByIndex[index] );

				continue;
			}

			needed.Add( local.EntryByIndex[index] );
		}

		// Values sent without the keys they belong to would be acknowledged but unreadable
		if ( needed.Count > 0 )
			needed.AddRange( _sendWithChanges );

		_sendWithChanges.Clear();
		return acknowledged;
	}

	// The objects in the cluster being written, marked sent when it goes out, so a cluster that turns out too big can
	// hand its last ones to the next
	readonly List<(ObjectState State, int Start, int FirstEntry, int EntryCount)> _clusterObjects = new();
	readonly List<LocalSnapshotState.Entry> _clusterEntries = new();
	byte[] _carried = new byte[4096];

	static int ClusterLimit => DeltaSnapshotCluster.MaxSize;

	// Measuring is what costs, so it waits until the raw size where the last measurement's compression says the cluster
	// will be over. That only decides when to measure: a cluster is always cut at the most objects that fit.
	int _measureAt;
	int _measuredAt;
	float _rawPerEncoded = 1;

	// Measuring encodes the cluster as it would be sent, so if it's sent at the last size that fit, that's the packet
	NetPacket _fitPacket;
	int _fitEnd = -1;

	// Other connections can test the same prefix. Keep its encoded length until this send completes.
	const int OversizeMeasureByteLimit = 256 * 1024;
	readonly record struct OversizeMeasurement( byte[] Bytes, int Length, int EncodedLength );
	readonly Dictionary<ulong, OversizeMeasurement> _oversizeMeasurements = new();
	int _oversizeMeasureBytes;

	int Measure( ref ByteStream writer, int end, int objectCount )
	{
		// Encoding adds at most 4 bytes, and without an engine nothing is encoded, see SendOverride
		if ( end + 4 <= ClusterLimit || SendOverride is not null ) return end;
		if ( end == _fitEnd ) return _fitPacket.Length;

		var position = writer.Position;
		WriteClusterCounts( ref writer, end, objectCount );
		writer.Position = position;

		var message = writer.ToSpan()[..end];
		var hash = XxHash3.HashToUInt64( message );
		var hasMeasurement = _oversizeMeasurements.TryGetValue( hash, out var oversizeMeasurement );
		if ( hasMeasurement && message.SequenceEqual( oversizeMeasurement.Bytes.AsSpan( 0, oversizeMeasurement.Length ) ) )
		{
			_rawPerEncoded = end / (float)oversizeMeasurement.EncodedLength;
			return oversizeMeasurement.EncodedLength;
		}

		NetPacket encoded = null;
		if ( _shared.Count != 0 )
		{
			var match = FindSharedMessage( message, hash );
			if ( match >= 0 ) encoded = _shared[match].Encoded;
		}

		// Counted if it's sent, see FlushCluster
		if ( encoded is null )
			encoded = Connection.EncodePacket( message, count: false );
		else
			encoded.AddReference();

		var length = encoded.Length;
		_rawPerEncoded = end / (float)length;

		if ( length > ClusterLimit )
		{
			encoded.Release();
			if ( !hasMeasurement && end <= OversizeMeasureByteLimit - _oversizeMeasureBytes )
			{
				var copy = global::System.Buffers.ArrayPool<byte>.Shared.Rent( end );
				message.CopyTo( copy );
				_oversizeMeasurements.Add( hash, new( copy, end, length ) );
				_oversizeMeasureBytes += end;
			}
			return length;
		}

		_fitPacket?.Release();
		_fitPacket = encoded;
		_fitEnd = end;
		return length;
	}

	NetPacket TakeFitPacket( int end )
	{
		if ( end != _fitEnd ) return null;

		var packet = _fitPacket;
		_fitPacket = null;
		_fitEnd = -1;
		return packet;
	}

	void ReleaseFitPacket()
	{
		_fitPacket?.Release();
		_fitPacket = null;
		_fitEnd = -1;
	}

	/// <summary>
	/// Cut the cluster being written until what's left fits in one packet once encoded.
	/// </summary>
	void Fit( ConnectionData target, ref ByteStream writer, ushort firstClusterId, ref int clusters )
	{
		while ( true )
		{
			var end = writer.Position;
			if ( end == _measuredAt ) return;

			var encoded = Measure( ref writer, end, _clusterObjects.Count );
			if ( encoded <= ClusterLimit || _clusterObjects.Count == 1 )
			{
				_measuredAt = end;
				_measureAt = end + Math.Max( 0, (int)((ClusterLimit - encoded) * _rawPerEncoded) );
				return;
			}

			// The most objects that still fit. Each measure compresses the prefix, so search rather than step back one at a time,
			// which is quadratic when a misjudged ratio lets many objects in before the first measure. The last fitting measure
			// is the one kept, so Close reuses its encoding.
			// Usually all but the last object fit, so try that first.
			int keep = 1, over = _clusterObjects.Count - 1;
			if ( over > 1 && Measure( ref writer, _clusterObjects[over].Start, over ) <= ClusterLimit ) keep = over;
			else over--;

			while ( keep < over )
			{
				var mid = (keep + over + 1) / 2;
				if ( Measure( ref writer, _clusterObjects[mid].Start, mid ) <= ClusterLimit ) keep = mid;
				else over = mid - 1;
			}

			Carry( target, ref writer, (ushort)(firstClusterId + clusters), keep );
			clusters++;
		}
	}

	/// <summary>
	/// Send the first <paramref name="keep"/> objects of the cluster being written and start the next with the rest.
	/// </summary>
	void Carry( ConnectionData target, ref ByteStream writer, ushort clusterId, int keep )
	{
		var cut = _clusterObjects[keep].Start;
		var end = writer.Position;
		var length = end - cut;

		if ( _carried.Length < length )
			_carried = new byte[length * 2];

		writer.ToSpan()[cut..end].CopyTo( _carried );
		writer.Position = cut;
		Close( target, ref writer, clusterId, keep );

		BeginCluster( ref writer, (ushort)(clusterId + 1) );

		var shift = writer.Position - cut;
		writer.Write<byte>( _carried.AsSpan( 0, length ) );

		for ( var i = 0; i < _clusterObjects.Count; i++ )
			_clusterObjects[i] = _clusterObjects[i] with { Start = _clusterObjects[i].Start + shift };
	}

	/// <summary>
	/// Send the first <paramref name="count"/> objects of the cluster being written, which ends at the writer's position.
	/// </summary>
	void Close( ConnectionData target, ref ByteStream writer, ushort clusterId, int count )
	{
		var entries = CollectionsMarshal.AsSpan( _clusterEntries );
		var used = count < _clusterObjects.Count ? _clusterObjects[count].FirstEntry : _clusterEntries.Count;
		var packet = SentPacket.Rent( Time, used );

		for ( var i = 0; i < count; i++ )
		{
			var (state, _, first, entryCount) = _clusterObjects[i];
			MarkSent( state, entries.Slice( first, entryCount ), packet.Values );
		}

		FlushCluster( target, ref writer, packet, clusterId, count );

		_clusterObjects.RemoveRange( 0, count );
		_clusterEntries.RemoveRange( 0, used );

		for ( var i = 0; i < _clusterObjects.Count; i++ )
			_clusterObjects[i] = _clusterObjects[i] with { FirstEntry = _clusterObjects[i].FirstEntry - used };
	}

	/// <summary>
	/// An object is our number for it, with its id until the receiver has it. Read back by OnDeltaSnapshotCluster.
	/// </summary>
	void WriteObject( ref ByteStream writer, ObjectState state, LocalSnapshotState local, List<LocalSnapshotState.Entry> entries )
	{
		SnapshotWire.WriteVarUInt( ref writer, (uint)local.NetIndex << 1 | (state.IdKnown ? 0u : 1u) );
		writer.Write( _netIndexGenerations[local.NetIndex] );
		if ( !state.IdKnown )
			writer.Write( local.ObjectId );

		SnapshotWire.WriteVarUInt( ref writer, local.Version );
		SnapshotWire.WriteVarUInt( ref writer, local.SnapshotId );
		SnapshotWire.WriteEntryCount( ref writer, entries.Count, local.FixedTransform );

		// Each entry's index, with its slot until the receiver has it, then its length prefixed value
		foreach ( var entry in entries )
		{
			var known = state.KnowsSlot( entry );
			SnapshotWire.WriteVarUInt( ref writer, (uint)entry.Index << 1 | (known ? 0u : 1u) );
			if ( !known )
				writer.Write( entry.Slot );

			WriteValue( ref writer, entry.Value );
		}
	}

	static void WriteValue( ref ByteStream writer, byte[] value )
	{
		SnapshotWire.WriteVarUInt( ref writer, (uint)(value?.Length ?? 0) );
		if ( value is { Length: > 0 } )
			writer.Write( value );
	}

	// A count, then each entry's slot and length prefixed value, see ReadSnapshot
	static void WriteEntryData( ref ByteStream writer, LocalSnapshotState local, List<LocalSnapshotState.Entry> entries )
	{
		SnapshotWire.WriteEntryCount( ref writer, entries.Count, local.FixedTransform );

		foreach ( var entry in entries )
		{
			SnapshotWire.WriteSlot( ref writer, entry.Slot );
			WriteValue( ref writer, entry.Value );
		}
	}

	void MarkSent( ObjectState state, ReadOnlySpan<LocalSnapshotState.Entry> entries, List<SentValue> record )
	{
		var local = state.Local;

		foreach ( var entry in entries )
		{
			state.Sent[entry.Index] = entry.Change;
			state.SentAt[entry.Index] = Time;
			record.Add( new SentValue( local.NetIndex, state.Resets, entry.Index, entry.Slot, entry.Change, local.SnapshotId, local.Version ) );
		}
	}

	// Only clusters carry our numbers for objects and their values, full snapshots go by id and slot
	void Acknowledge( ConnectionData target, SentPacket sent, HashSet<uint> rejected, bool cluster )
	{
		// Never quicker than our own sends, values only go out on those
		target.AddRoundTrip( Time - sent.SentTime, Game.ActiveScene?.NetworkRate ?? 0 );

		var objects = target.Objects;

		foreach ( var value in sent.Values )
		{
			if ( value.NetIndex >= objects.Length || objects[value.NetIndex] is not { } state )
				continue;

			if ( state.Resets != value.Resets || state.Local.Version != value.Version )
				continue;

			// Did the client reject this snapshot? Maybe the game object didn't exist yet.
			if ( rejected is not null && rejected.Contains( (uint)value.NetIndex ) )
			{
				// They may have lost our numbers for it
				state.IdKnown = false;
				Array.Clear( state.KnownSlots );
				OnRejected( target, state );
				continue;
			}

			state.RejectedSince = -1;
			state.OwnershipResent = 0;

			if ( cluster )
			{
				state.IdKnown = true;

				// Out of order, an older one may be of an entry the index had before
				if ( value.Change > state.KnownSlots[value.Index].Change )
					state.KnownSlots[value.Index] = new KnownSlot( value.Slot, value.Change );
			}

			if ( value.Change > state.Acked[value.Index] )
				state.Acked[value.Index] = value.Change;
		}

		sent.Return();
	}

	/// <summary>
	/// How long a peer turns an object's snapshots away before the host tells it who owns it.
	/// </summary>
	const float RejectedRepairSeconds = 1;

	/// <summary>
	/// A peer that's missing the object rejects it too, which this doesn't fix, so it stops after a few.
	/// </summary>
	const int MaxOwnershipResends = 3;

	/// <summary>
	/// A peer that keeps rejecting what the host sends of an object most likely has an older ownership version, from a
	/// change it never got: one from a peer that left while it was on its way. Telling it again fixes that, and
	/// changes nothing for a peer that rejects for another reason.
	/// </summary>
	void OnRejected( ConnectionData target, ObjectState state )
	{
		if ( !Networking.IsHost || state.OwnershipResent >= MaxOwnershipResends )
			return;

		if ( state.RejectedSince < 0 )
		{
			state.RejectedSince = Time;
			return;
		}

		if ( Time - state.RejectedSince < RejectedRepairSeconds )
			return;

		// Not something they have, like what their join snapshot left out until they can see it
		var go = Game.ActiveScene?.Directory.FindByGuid( state.Local.ObjectId );
		if ( go?._net is null || target.Connection is null || !go._net.HasSentCreate( target.Connection ) )
			return;

		state.RejectedSince = Time;
		state.OwnershipResent++;
		go.Network.ResendOwnership( target.Connection );

		// What they hold came from the owner they thought it had, send all of ours again once they take it
		state.ForgetAcks();
		state.Local.AckedByConnections = -1;
	}

	/// <summary>
	/// Our numbers for the objects in a cluster they turned away. Snapshot ids count per object, so two in one cluster
	/// can share one.
	/// </summary>
	private readonly HashSet<uint> _rejected = new( 32 );

	/// <summary>
	/// Acknowledgements of the clusters we sent, several in one message: a count, then for each the cluster id and
	/// the numbers of the objects in it that were rejected.
	/// </summary>
	public void OnDeltaSnapshotClusterAck( Connection source, ByteStream message )
	{
		var connectionData = GetConnection( source );
		var count = message.Read<ushort>();

		for ( var a = 0; a < count; a++ )
		{
			var clusterId = message.Read<ushort>();
			var rejectedCount = message.Read<ushort>();

			_rejected.Clear();

			for ( var i = 0; i < rejectedCount; i++ )
			{
				_rejected.Add( message.Read<uint>() );
			}

			if ( connectionData.SentClusters.Remove( clusterId, out var sent ) )
				Acknowledge( connectionData, sent, _rejected, true );
		}
	}

	const NetFlags AckFlags = NetFlags.Unreliable | NetFlags.DiscardOnDelay;

	/// <summary>
	/// Send the acknowledgements of the clusters received since the last call, one message per connection. The ones for
	/// peers behind the host go up together, on a full server that's everyone for every update.
	/// </summary>
	public void FlushAcks()
	{
		var together = SendOverride is null && System?.NetworkSystem is { IsHost: false };
		var parts = ByteStream.Create( ClusterLimit );

		foreach ( var data in Connections.Values )
		{
			if ( data.PendingAckCount == 0 )
				continue;

			var relayed = together && data.Connection.RelayFor( AckFlags );
			var bs = ByteStream.Create( data.PendingAckLength + 8 );

			if ( relayed )
			{
				bs.Write( InternalMessageType.DeltaSnapshotClusterAck );
				bs.Write( data.PendingAckLength + 2 );
			}

			bs.Write( (ushort)data.PendingAckCount );
			bs.Write( data.PendingAcks.AsSpan( 0, data.PendingAckLength ) );

			if ( relayed )
				AddPart( ref parts, data.Connection.Id, bs.ToSpan() );
			else
				SendMessage( data.Connection, InternalMessageType.DeltaSnapshotClusterAck, bs.ToSpan(), AckFlags );

			bs.Dispose();
			data.PendingAckLength = 0;
			data.PendingAckCount = 0;
		}

		SendParts( ref parts );
		parts.Dispose();
	}

	/// <summary>
	/// Add an acknowledgement to the <see cref="InternalMessageType.MulticastParts"/> going up, which goes first if it
	/// wouldn't fit a packet with this in it: losing any packet of a message loses all of it.
	/// </summary>
	void AddPart( ref ByteStream parts, Guid target, ReadOnlySpan<byte> message )
	{
		// One byte says how it's encoded
		if ( parts.Position + 16 + 4 + message.Length > ClusterLimit - 1 )
			SendParts( ref parts );

		if ( parts.Position == 0 )
		{
			parts.Write( InternalMessageType.MulticastParts );
			parts.Write( (byte)AckFlags );
		}

		parts.Write( target );
		parts.WriteArray( message );
	}

	void SendParts( ref ByteStream parts )
	{
		if ( parts.Position == 0 )
			return;

		// Without a host they're lost, and what they were for is sent again
		if ( Connection.Host is { } host and not MockConnection && host.PaceRelayed( parts.Position - 2, AckFlags ) )
		{
			var encoded = Connection.EncodePacket( parts.ToSpan().Slice( 0, parts.Position ) );
			host.Send( encoded, AckFlags );
			encoded.Release();
		}

		parts.Position = 0;
	}

	/// <summary>
	/// Copy what's left of <paramref name="reader"/> into a pooled buffer. Received values point into it, so it's
	/// returned once the message has been handled.
	/// </summary>
	static byte[] CopyMessage( ByteStream reader, out int length )
	{
		var remaining = reader.GetRemainingBytes();
		var buffer = global::System.Buffers.ArrayPool<byte>.Shared.Rent( Math.Max( 1, remaining.Length ) );
		remaining.CopyTo( buffer );
		length = remaining.Length;
		return buffer;
	}

	/// <summary>
	/// Read one object's slots into a pooled snapshot, leaving out values older than ones we already have. In a
	/// cluster, entries go by index: <paramref name="remote"/> has their slots, or <paramref name="unknown"/> is set.
	/// </summary>
	static DeltaSnapshot ReadSnapshot( ref ByteStream reader, byte[] buffer, ConnectionData connectionData, Guid objectId, uint snapshotId, SnapshotClock.PacketTime time, bool accept, bool cluster, RemoteObject remote, ref bool unknown )
	{
		var (dataCount, fixedTransform) = SnapshotWire.ReadEntryCount( ref reader );
		var snapshot = accept ? DeltaSnapshot.Pool.Rent() : null;
		RemoteSnapshotState state = null;

		if ( accept && !connectionData.RemoteSnapshotStates.TryGetValue( objectId, out state ) )
			state = connectionData.RemoteSnapshotStates[objectId] = new RemoteSnapshotState { ObjectId = objectId };

		for ( var j = 0; j < dataCount; j++ )
		{
			var slot = 0;
			var stale = false;

			if ( !cluster )
			{
				slot = SnapshotWire.ReadSlot( ref reader );
			}
			else
			{
				var key = SnapshotWire.ReadVarUInt( ref reader );
				var index = (int)(key >> 1);

				if ( (key & 1) != 0 )
				{
					slot = reader.Read<int>();

					// Not from snapshots we turn away, their version may have given the index to another slot
					if ( accept )
						remote?.SetSlot( index, slot, snapshotId );
				}
				else if ( remote is null || !remote.Slots.TryGetValue( index, out var mapping ) )
				{
					unknown = true;
				}
				else
				{
					// Older than where we learned the slot, the index may have stood for another then
					slot = mapping.Slot;
					stale = RemoteSnapshotState.IsNewer( mapping.SnapshotId, snapshotId );
				}
			}

			var length = (int)SnapshotWire.ReadVarUInt( ref reader );
			if ( length > MaxValueBytes )
				throw new System.IO.InvalidDataException( $"Snapshot value of {length} bytes" );

			reader.EnsureCanRead( length );
			reader.Position += length;

			if ( accept && !unknown && !stale && state.Accept( slot, snapshotId ) )
				snapshot.AddSerialized( slot, buffer.AsMemory( reader.Position - length, length ) );
		}

		snapshot?.SetTime( time, fixedTransform );

		return snapshot;
	}

	// Far more than any scene has, it only stops a bad packet growing the table
	const int MaxNetIndex = 1 << 22;

	public void OnDeltaSnapshotCluster( Connection source, ByteStream message )
	{
		var scene = Game.ActiveScene;
		if ( FindSnapshotterOverride is null && !scene.IsValid() ) return;

		var buffer = CopyMessage( message, out var length );
		var reader = ByteStream.CreateReader( buffer.AsSpan( 0, length ) );

		try
		{
			var clusterId = reader.Read<ushort>();
			var connectionData = GetConnection( source );
			var count = (int)reader.Read<ushort>();
			var time = connectionData.Clock.ToLocalTime( reader.Read<long>() );

			_rejected.Clear();

			for ( var i = 0; i < count; i++ )
			{
				var number = SnapshotWire.ReadVarUInt( ref reader );
				var index = (int)(number >> 1);
				if ( index > MaxNetIndex )
					throw new System.IO.InvalidDataException( $"Snapshot object number {index}" );

				var generation = reader.Read<byte>();

				// Unknown when we've reset since: rejecting it has them send the ids again
				var remote = connectionData.GetRemoteObject( index, generation );

				if ( (number & 1) != 0 )
				{
					// Only kept for objects we have, one number each, so a bad packet can't fill the table
					var id = reader.Read<Guid>();
					remote = FindSnapshotter( scene, id ) is null ? null : connectionData.SetRemoteObject( index, generation, id );
				}

				var objectId = remote?.Id ?? Guid.Empty;
				var version = (ushort)SnapshotWire.ReadVarUInt( ref reader );
				var snapshotId = SnapshotWire.ReadVarUInt( ref reader );

				var snapshotter = remote is null ? null : FindSnapshotter( scene, objectId );
				var valid = snapshotter is not null && snapshotter.SnapshotVersion == version && snapshotter.AcceptsSnapshotFrom( source );
				var unknown = false;

				var snapshot = ReadSnapshot( ref reader, buffer, connectionData, objectId, snapshotId, time, valid, true, remote, ref unknown );

				if ( !valid || unknown )
				{
					snapshot?.Release();
					_rejected.Add( (uint)index );
					continue;
				}

				if ( !snapshotter.OnSnapshot( source, snapshot ) )
				{
					_rejected.Add( (uint)index );
				}

				snapshot.Release();
			}

			// Sent with the others from this connection, see FlushAcks
			connectionData.AddPendingAck( clusterId, _rejected );
		}
		finally
		{
			reader.Dispose();
			global::System.Buffers.ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	public void OnDeltaSnapshotAck( Connection source, ByteStream message )
	{
		var objectId = message.Read<Guid>();
		var snapshotId = message.Read<uint>();
		var connectionData = GetConnection( source );

		if ( !connectionData.SentSnapshots.Remove( (objectId, snapshotId), out var sent ) )
			return;

		Acknowledge( connectionData, sent, null, false );
	}

	public void OnDeltaSnapshot( Connection source, ByteStream message )
	{
		var scene = Game.ActiveScene;
		if ( FindSnapshotterOverride is null && !scene.IsValid() ) return;

		var connectionData = GetConnection( source );
		var buffer = CopyMessage( message, out var length );
		var reader = ByteStream.CreateReader( buffer.AsSpan( 0, length ) );

		try
		{
			var objectId = reader.Read<Guid>();
			var version = reader.Read<ushort>();
			var snapshotId = reader.Read<uint>();
			var time = connectionData.Clock.ToLocalTime( reader.Read<long>() );

			var snapshotter = FindSnapshotter( scene, objectId );
			if ( snapshotter is null || snapshotter.SnapshotVersion != version || !snapshotter.AcceptsSnapshotFrom( source ) )
				return;

			var unknown = false;
			var snapshot = ReadSnapshot( ref reader, buffer, connectionData, objectId, snapshotId, time, true, false, null, ref unknown );
			var applied = snapshotter.OnSnapshot( source, snapshot );
			snapshot.Release();

			if ( !applied )
				return;

			var ackBs = ByteStream.Create( 32 );
			ackBs.Write( objectId );
			ackBs.Write( snapshotId );

			SendMessage( source, InternalMessageType.DeltaSnapshotAck, ackBs.ToSpan(),
				NetFlags.Unreliable | NetFlags.DiscardOnDelay );

			ackBs.Dispose();
		}
		finally
		{
			reader.Dispose();
			global::System.Buffers.ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	/// <summary>
	/// Create a new snapshot id for the provided <see cref="NetworkObject"/>.
	/// </summary>
	public uint CreateSnapshotId( Guid objectId )
	{
		ref var id = ref CollectionsMarshal.GetValueRefOrAddDefault( LastSentSnapshotIds, objectId, out bool exists );

		if ( exists )
			id++;

		return id;
	}

	/// <summary>
	/// Capture one send time and completed step for all objects in this update.
	/// Resends and acknowledgements use real time even when simulation is paused.
	/// </summary>
	internal void UpdateTime()
	{
		Time = RealTime.Now;
		SendTime = Sandbox.Time.NowDouble;
		FixedTime = Game.ActiveScene?.FixedTime ?? SendTime;
		_packedTime = SnapshotWire.PackTime( SendTime, FixedTime );
	}

	/// <summary>
	/// Game time written into what we send, see <see cref="SnapshotClock.ToLocalTime"/>.
	/// </summary>
	internal double SendTime { get; private set; }
	internal double FixedTime { get; private set; }
	long _packedTime;

	private readonly record struct PendingEmptyAck( ConnectionData Target, ushort ClusterId, RealTimeSince TimeSince );
	private readonly List<PendingEmptyAck> _pendingEmptyAcks = new();

	/// <summary>
	/// Tick the snapshot system and clear any out-of-date data.
	/// </summary>
	public void Tick()
	{
		foreach ( var c in Connections.Values )
		{
			c.Tick( Time );
		}

		ProcessPendingEmptyAcks();
	}

	private void ProcessPendingEmptyAcks()
	{
		for ( var i = _pendingEmptyAcks.Count - 1; i >= 0; i-- )
		{
			var ack = _pendingEmptyAcks[i];

			if ( ack.TimeSince < 0.05f ) continue;

			_pendingEmptyAcks.RemoveAt( i );

			if ( ack.Target.SentClusters.Remove( ack.ClusterId, out var sent ) )
				Acknowledge( ack.Target, sent, null, true );
		}
	}

	/// <summary>
	/// Bumped whenever the connections we send to change, objects acknowledged by everyone before need checking again.
	/// </summary>
	private int _connectionSet;
	private long _connectionSetKey;

	void UpdateConnectionSet( Connection[] connections )
	{
		long key = connections.Length;

		foreach ( var connection in connections )
			key += connection.Id.GetHashCode() * unchecked((long)0x9E3779B97F4A7C15UL);

		if ( key == _connectionSetKey )
			return;

		_connectionSetKey = key;
		_connectionSet++;
	}

	private readonly List<(IDeltaSnapshot Source, LocalSnapshotState Local, uint Revision)> _pending = new();
	private readonly List<int> _cleanCounts = new();
	private readonly List<LocalSnapshotState.Entry> _needed = new();
	private ushort _nextClusterId;

	static readonly ProfileScope CpuSendClusters = new( "Snapshots.SendClusters" );

	/// <summary>
	/// Send a delta snapshot for a set of networked objects to the specified connections.
	/// </summary>
	public void Send( ReadOnlySpan<IDeltaSnapshot> objects, Connection[] connections )
	{
		_pending.Clear();
		_cleanCounts.Clear();
		UpdateConnectionSet( connections );

		foreach ( var nwo in objects )
		{
			var revision = nwo.DirtyRevision;
			nwo.IsFullyUpdated = false;

			// Don't send updates about objects we don't own. The host can always send updates though
			// because there may be FromHost sync vars.
			if ( nwo.IsProxy && !Networking.IsHost )
			{
				nwo.IsFullyUpdated = true;
				continue;
			}

			if ( connections.Length == 0 )
			{
				// Discard reliable collection deltas even without recipients: future peers get a full baseline.
				nwo.SendNetworkUpdate( true );
				nwo.IsFullyUpdated = revision == nwo.DirtyRevision;
				continue;
			}

			var isAnyVisible = nwo.UpdateTransmitState( connections );

			// No point doing anything else if no connections can even see this object.
			if ( !isAnyVisible )
			{
				nwo.SendNetworkUpdate( true );
				continue;
			}

			var local = nwo.WriteSnapshotState();
			nwo.SendNetworkUpdate();

			ClearRemovedSlots( local );

			// Do we even need to send this to anybody?
			if ( local.AckedByConnections == _connectionSet || local.Size == 0 )
			{
				nwo.IsFullyUpdated = revision == nwo.DirtyRevision;
				continue;
			}

			AssignNetIndex( local );
			_pending.Add( (nwo, local, revision) );
			_cleanCounts.Add( 0 );
		}

		if ( _pending.Count == 0 )
			return;

		using var sendClusters = CpuSendClusters.Start();

		var firstClusterId = _nextClusterId;
		var clustersUsed = 0;

		try
		{
			foreach ( var connection in connections )
			{
				var used = SendClusters( GetConnection( connection ), firstClusterId );
				clustersUsed = Math.Max( clustersUsed, used );
			}
		}
		finally
		{
			foreach ( var measurement in _oversizeMeasurements.Values )
				global::System.Buffers.ArrayPool<byte>.Shared.Return( measurement.Bytes );
			_oversizeMeasurements.Clear();
			_oversizeMeasureBytes = 0;
			FlushShared();
			FlushReliableShared();
		}

		_nextClusterId = (ushort)(firstClusterId + clustersUsed);

		for ( var i = 0; i < _pending.Count; i++ )
		{
			var (source, local, revision) = _pending[i];
			var isFullyUpdated = _cleanCounts[i] == connections.Length;
			local.AckedByConnections = isFullyUpdated ? _connectionSet : -1;
			source.IsFullyUpdated = isFullyUpdated && revision == source.DirtyRevision;
		}
	}

	/// <summary>
	/// Pack what this connection needs of the pending objects into clusters and send them. Clusters are numbered
	/// from <paramref name="firstClusterId"/> for every connection, so connections that need the same get the same bytes.
	/// </summary>
	int SendClusters( ConnectionData target, ushort firstClusterId )
	{
		var connection = target.Connection;
		var writer = new ByteStream( DeltaSnapshotCluster.MaxSize * 4 );
		var clusters = 0;

		_clusterObjects.Clear();
		_clusterEntries.Clear();

		try
		{
			for ( var i = 0; i < _pending.Count; i++ )
			{
				var (source, local, _) = _pending[i];

				// Culled for this connection: nothing to send and nothing to wait for
				if ( !source.ShouldTransmit( connection ) )
				{
					_cleanCounts[i]++;
					continue;
				}

				var state = target.Get( local );

				if ( state.CleanAt == local.LastChange )
				{
					_cleanCounts[i]++;
					continue;
				}

				_needed.Clear();

				if ( CollectNeeded( local, state, _needed, false, target.ResendTime ) )
				{
					state.CleanAt = local.LastChange;
					_cleanCounts[i]++;
					continue;
				}

				if ( _needed.Count == 0 )
					continue;

				if ( NeedsReliable( _needed ) )
				{
					SplitReliable( state, _needed, _reliableEntries );
					if ( _reliableEntries.Count > 0 )
						SendReliably( target, state, local, _reliableEntries );

					if ( _needed.Count == 0 )
						continue;
				}

				if ( _clusterObjects.Count == 0 )
					BeginCluster( ref writer, (ushort)(firstClusterId + clusters) );

				_clusterObjects.Add( (state, writer.Position, _clusterEntries.Count, _needed.Count) );
				_clusterEntries.AddRange( _needed );
				WriteObject( ref writer, state, local, _needed );

				if ( writer.Position > _measureAt )
					Fit( target, ref writer, firstClusterId, ref clusters );
			}

			if ( _clusterObjects.Count > 0 )
			{
				Fit( target, ref writer, firstClusterId, ref clusters );
				Close( target, ref writer, (ushort)(firstClusterId + clusters), _clusterObjects.Count );
				clusters++;
			}
		}
		finally
		{
			ReleaseFitPacket();
			writer.Dispose();
		}

		return clusters;
	}

	// The whole message is written, so identical ones can share one encoding. Lengths are filled in when flushing.
	const int ClusterCountOffset = 1 + 4 + 2;

	void BeginCluster( ref ByteStream writer, ushort clusterId )
	{
		ReleaseFitPacket();
		_measureAt = Math.Max( ClusterLimit, (int)(ClusterLimit * _rawPerEncoded) );
		_measuredAt = -1;
		writer.Position = 0;
		writer.Write( InternalMessageType.DeltaSnapshotCluster );
		writer.Write( 0 );
		writer.Write( clusterId );
		writer.Write( (ushort)0 );
		writer.Write( _packedTime );
	}

	// The length and object count, filled in once the cluster's contents are known
	static void WriteClusterCounts( ref ByteStream writer, int end, int objectCount )
	{
		writer.Position = 1;
		writer.Write( end - 5 );
		writer.Position = ClusterCountOffset;
		writer.Write( (ushort)objectCount );
	}

	void FlushCluster( ConnectionData target, ref ByteStream writer, SentPacket packet, ushort clusterId, int objectCount )
	{
		var end = writer.Position;
		WriteClusterCounts( ref writer, end, objectCount );
		writer.Position = end;

		var message = writer.ToSpan().Slice( 0, end );
		var connection = target.Connection;

		if ( !SendsDirect( connection ) )
		{
			SendMessage( connection, InternalMessageType.DeltaSnapshotCluster, message[5..], ClusterFlags );
		}
		else
		{
			ref var shared = ref Share( message );

			// Peers we only reach through the host go up together, see FlushShared
			if ( connection.RelayFor( ClusterFlags ) )
				(shared.RelayTargets ??= _targetLists.TryPop( out var list ) ? list : new()).Add( connection );
			else
			{
				if ( shared.Encoded is null && (shared.Encoded = TakeFitPacket( end )) is not null )
					Connection.RecordSent( message );

				connection.Send( shared.Encoded ??= Connection.EncodePacket( message ), ClusterFlags );
			}
		}

		// Cluster ids wrap, so in theory an old unacknowledged one could still be here
		if ( target.SentClusters.Remove( clusterId, out var replaced ) )
			replaced.Return();

		target.SentClusters[clusterId] = packet;

		// For empty connections, we still want to "receive" acknowledgements for benchmarking purposes
		if ( connection is EmptyConnection )
		{
			_pendingEmptyAcks.Add( new PendingEmptyAck( target, clusterId, 0f ) );
		}
	}

	const NetFlags ClusterFlags = NetFlags.Unreliable | NetFlags.SendImmediate;

	/// <summary>
	/// A cluster message several connections need byte for byte: compressed once for the direct ones, sent up to the
	/// host once for the ones behind it.
	/// </summary>
	struct SharedMessage
	{
		public ulong Hash;
		public byte[] Bytes;
		public int Length;
		public NetPacket Encoded;
		public List<Connection> RelayTargets;
		public int NextSameHash;
	}

	private readonly List<SharedMessage> _shared = new();
	private readonly Dictionary<ulong, int> _sharedByHash = new();
	private readonly Stack<List<Connection>> _targetLists = new();

	int FindSharedMessage( ReadOnlySpan<byte> message, ulong hash )
	{
		if ( !_sharedByHash.TryGetValue( hash, out var i ) )
			return -1;

		var shared = CollectionsMarshal.AsSpan( _shared );
		for ( ; i >= 0; i = shared[i].NextSameHash )
		{
			if ( message.SequenceEqual( shared[i].Bytes.AsSpan( 0, shared[i].Length ) ) )
				return i;
		}
		return -1;
	}

	ref SharedMessage Share( ReadOnlySpan<byte> message )
	{
		var hash = XxHash3.HashToUInt64( message );
		var match = FindSharedMessage( message, hash );
		if ( match >= 0 )
			return ref CollectionsMarshal.AsSpan( _shared )[match];

		var copy = global::System.Buffers.ArrayPool<byte>.Shared.Rent( message.Length );
		message.CopyTo( copy );
		var index = _shared.Count;
		var next = _sharedByHash.TryGetValue( hash, out var head ) ? head : -1;
		_shared.Add( new SharedMessage { Hash = hash, Bytes = copy, Length = message.Length, NextSameHash = next } );
		_sharedByHash[hash] = index;

		return ref CollectionsMarshal.AsSpan( _shared )[index];
	}

	/// <summary>
	/// Send the clusters for peers behind the host, one multicast for each set of peers that need the same bytes, and
	/// let go of this frame's shared messages.
	/// </summary>
	void FlushShared()
	{
		foreach ( var shared in _shared )
		{
			if ( shared.RelayTargets is not null )
			{
				System.NetworkSystem.SendMulticast( shared.RelayTargets, shared.Bytes.AsSpan( 0, shared.Length ), ClusterFlags, counted: shared.Encoded is not null );
				shared.RelayTargets.Clear();
				_targetLists.Push( shared.RelayTargets );
			}

			shared.Encoded?.Release();
			global::System.Buffers.ArrayPool<byte>.Shared.Return( shared.Bytes );
		}

		_shared.Clear();
		_sharedByHash.Clear();
	}

	/// <summary>
	/// More than this to send of one object and its values too big for a packet go in a reliable message of their own
	/// instead of a cluster. A cluster is unreliable and lost with any of its packets, so values this big (a dupe's
	/// JSON, a long list) would rarely arrive, or never past Steam's largest message, and go out again on every resend.
	/// </summary>
	internal const int ReliableObjectBytes = 64 * 1024;

	/// <summary>
	/// The biggest value a receiver reads, see <see cref="ReadSnapshot"/>. Bigger ones aren't sent at all.
	/// </summary>
	internal const int MaxValueBytes = 16 * 1024 * 1024;

	readonly List<LocalSnapshotState.Entry> _reliableEntries = new();

	static bool NeedsReliable( List<LocalSnapshotState.Entry> entries )
	{
		long bytes = 0;
		foreach ( var entry in entries )
			bytes += entry.Value?.Length ?? 0;

		return bytes > ReliableObjectBytes;
	}

	/// <summary>
	/// Move the values too big for a packet out of <paramref name="needed"/> into <paramref name="reliable"/>, the rest
	/// still go in clusters. All of them go reliably when a key the others are read with is one. Nothing moves when no
	/// value is that big: an object's values aren't split across clusters, so they go in one bigger than a packet, as any
	/// object's that doesn't fit.
	/// </summary>
	void SplitReliable( ObjectState state, List<LocalSnapshotState.Entry> needed, List<LocalSnapshotState.Entry> reliable )
	{
		reliable.Clear();
		var big = false;
		var keys = false;

		foreach ( var entry in needed )
		{
			var length = entry.Value?.Length ?? 0;
			if ( length <= ClusterLimit )
				continue;

			big = true;

			if ( length > MaxValueBytes )
			{
				// Keys the others are read with: none of them go without it, they'd be taken as theirs and dropped
				if ( entry.SendWithChanges )
				{
					reliable.Clear();
					needed.Clear();
					return;
				}

				// Bigger than a receiver reads, so never sent. Taken as theirs, so the object settles until it changes again.
				state.Acked[entry.Index] = entry.Change;
				continue;
			}

			reliable.Add( entry );
			keys |= entry.SendWithChanges;
		}

		if ( !big )
			return;

		needed.RemoveAll( x => (x.Value?.Length ?? 0) > ClusterLimit );

		if ( keys )
		{
			reliable.AddRange( needed );
			needed.Clear();
			return;
		}

		// Small keys go along too: a reliable value that arrives before its keys can't be read, and isn't sent again
		if ( reliable.Count > 0 )
		{
			foreach ( var entry in needed )
			{
				if ( entry.SendWithChanges )
					reliable.Add( entry );
			}
		}
	}

	/// <summary>
	/// Send these entries of an object to <paramref name="target"/> reliably. Steam delivers them, so they count as
	/// theirs from here: nothing waits on an answer or sends them again. A receiver only turns one away when it doesn't
	/// have the object any more, or across a change of its snapshot version, which comes with an ownership change or a
	/// refresh, and both send it everything again.
	/// </summary>
	void SendReliably( ConnectionData target, ObjectState state, LocalSnapshotState local, List<LocalSnapshotState.Entry> entries )
	{
		SendReliable( target.Connection, local, entries );

		foreach ( var entry in entries )
		{
			state.Sent[entry.Index] = entry.Change;
			state.SentAt[entry.Index] = Time;
			if ( entry.Change > state.Acked[entry.Index] )
				state.Acked[entry.Index] = entry.Change;
		}
	}

	/// <summary>
	/// Several values can come to more than the host takes in one message, so past this they're split over more of them.
	/// </summary>
	internal const int ReliableMessageBytes = 3 * 1024 * 1024;

	readonly List<LocalSnapshotState.Entry> _reliablePart = new();

	/// <summary>
	/// Send these entries of an object reliably. Peers behind the host get theirs with <see cref="FlushReliableShared"/>.
	/// </summary>
	void SendReliable( Connection connection, LocalSnapshotState local, List<LocalSnapshotState.Entry> entries )
	{
		long bytes = 0;
		foreach ( var entry in entries )
			bytes += entry.Value?.Length ?? 0;

		if ( bytes <= ReliableMessageBytes )
		{
			SendReliablePart( connection, local, entries );
			return;
		}

		bytes = 0;
		_reliablePart.Clear();

		// Keys first, the others are read with them
		foreach ( var keys in (ReadOnlySpan<bool>)[true, false] )
		{
			foreach ( var entry in entries )
			{
				if ( entry.SendWithChanges != keys )
					continue;

				var length = entry.Value?.Length ?? 0;
				if ( bytes + length > ReliableMessageBytes && _reliablePart.Count > 0 )
				{
					SendReliablePart( connection, local, _reliablePart );
					_reliablePart.Clear();
					bytes = 0;
				}

				_reliablePart.Add( entry );
				bytes += length;
			}
		}

		SendReliablePart( connection, local, _reliablePart );
		_reliablePart.Clear();
	}

	void SendReliablePart( Connection connection, LocalSnapshotState local, List<LocalSnapshotState.Entry> entries )
	{
		if ( !SendsDirect( connection ) )
		{
			using var writer = WriteSnapshot( local, entries );
			SendMessage( connection, InternalMessageType.DeltaSnapshot, writer.ToSpan(), NetFlags.Reliable );
			return;
		}

		var shared = ShareReliable( local, entries );

		// One that's waiting on sends of its own gets this after them
		if ( connection.RelayFor( NetFlags.Reliable ) && !connection.HasPendingSends )
			shared.RelayTargets.Add( connection );
		else
			connection.Send( shared.Encoded, NetFlags.Reliable, ref shared.Packets );
	}

	/// <summary>
	/// We send to it ourselves, rather than through a test's <see cref="SendOverride"/> or to a peer we don't know.
	/// </summary>
	bool SendsDirect( Connection connection ) =>
		SendOverride is null && (connection is MockConnection || System.NetworkSystem.FindConnection( connection.Id ) == connection);

	sealed class ReliableMessage
	{
		public LocalSnapshotState Local;
		public uint SnapshotId;
		public ushort Version;
		public (int Slot, long Change)[] Entries;
		public NetPacket Encoded;
		public int NextSameHash;

		// Its chunks, made once for every connection it goes to
		public byte[][] Packets;

		public readonly List<Connection> RelayTargets = new();
	}

	readonly List<ReliableMessage> _reliableShared = new();
	readonly Dictionary<int, int> _reliableSharedByHash = new();

	static int HashReliableKey( LocalSnapshotState local, List<LocalSnapshotState.Entry> entries )
	{
		var hc = new HashCode();
		hc.Add( local );
		hc.Add( local.SnapshotId );
		hc.Add( local.Version );
		hc.Add( entries.Count );
		for ( var i = 0; i < entries.Count; i++ )
		{
			hc.Add( entries[i].Slot );
			hc.Add( entries[i].Change );
		}
		return hc.ToHashCode();
	}

	/// <summary>
	/// The encoded message for these entries. Its bytes follow from the object, its snapshot and which value of each
	/// slot, so connections that need the same get one message, written, compressed and chunked once.
	/// </summary>
	ReliableMessage ShareReliable( LocalSnapshotState local, List<LocalSnapshotState.Entry> entries )
	{
		var hash = HashReliableKey( local, entries );
		if ( _reliableSharedByHash.TryGetValue( hash, out var i ) )
		{
			for ( ; i >= 0; i = _reliableShared[i].NextSameHash )
			{
				var shared = _reliableShared[i];
				if ( shared.Local != local || shared.SnapshotId != local.SnapshotId || shared.Version != local.Version || shared.Entries.Length != entries.Count )
					continue;

				var same = true;
				for ( var j = 0; j < entries.Count && same; j++ )
					same = shared.Entries[j] == (entries[j].Slot, entries[j].Change);

				if ( same )
					return shared;
			}
		}

		using var snapshot = WriteSnapshot( local, entries );
		var message = ByteStream.Create( snapshot.Length + 16 );

		try
		{
			message.Write( InternalMessageType.DeltaSnapshot );
			message.Write( snapshot.Length );
			message.Write( snapshot.ToSpan() );

			var index = _reliableShared.Count;
			var next = _reliableSharedByHash.TryGetValue( hash, out var head ) ? head : -1;
			var made = new ReliableMessage
			{
				Local = local,
				SnapshotId = local.SnapshotId,
				Version = local.Version,
				Entries = entries.Select( x => (x.Slot, x.Change) ).ToArray(),
				Encoded = Connection.EncodePacket( message.ToSpan() ),
				NextSameHash = next,
			};

			_reliableShared.Add( made );
			_reliableSharedByHash[hash] = index;
			return made;
		}
		finally
		{
			message.Dispose();
		}
	}

	/// <summary>
	/// Send the reliable messages for peers behind the host, each up to it once, and let go of them all.
	/// </summary>
	void FlushReliableShared()
	{
		foreach ( var shared in _reliableShared )
		{
			if ( shared.RelayTargets.Count > 0 )
				System.NetworkSystem.SendMulticast( shared.RelayTargets, Connection.Decode( shared.Encoded.Span ), NetFlags.Reliable, counted: true );

			shared.Encoded.Release();
		}

		_reliableShared.Clear();
		_reliableSharedByHash.Clear();
	}

	readonly List<Connection> _singleSendConnections = new();

	/// <summary>
	/// Send everything this object has to every connection, reliably, like when its owner changes.
	/// </summary>
	public void SendFull( IDeltaSnapshot snapshotter )
	{
		if ( snapshotter is null ) return;

		var local = snapshotter.WriteSnapshotState();
		snapshotter.SendNetworkUpdate();

		ClearRemovedSlots( local );

		if ( local.Size == 0 )
			return;

		AssignNetIndex( local );

		System.CollectConnections( _singleSendConnections, Connection.ChannelState.Snapshot );

		foreach ( var connection in _singleSendConnections )
		{
			var target = GetConnection( connection );
			var state = target.Get( local );

			_needed.Clear();
			CollectNeeded( local, state, _needed, true, target.ResendTime );

			if ( _needed.Count == 0 )
				continue;

			SendReliable( connection, local, _needed );

			var packet = SentPacket.Rent( Time, _needed.Count );
			MarkSent( state, CollectionsMarshal.AsSpan( _needed ), packet.Values );

			if ( target.SentSnapshots.Remove( (local.ObjectId, local.SnapshotId), out var replaced ) )
				replaced.Return();

			target.SentSnapshots[(local.ObjectId, local.SnapshotId)] = packet;
		}

		// Before whatever the caller sends next, like who owns it now
		FlushReliableShared();
	}

	/// <summary>
	/// Clear all <see cref="RemoteSnapshotState"/> of removed slots from a <see cref="LocalSnapshotState"/>.
	/// </summary>
	void ClearRemovedSlots( LocalSnapshotState localState )
	{
		if ( localState.RemovedSlots.Count == 0 )
			return;

		foreach ( var connection in Connections.Values )
		{
			if ( !connection.RemoteSnapshotStates.TryGetValue( localState.ObjectId, out var state ) )
				continue;

			foreach ( var slot in localState.RemovedSlots )
			{
				state.Remove( slot );
			}
		}

		localState.RemovedSlots.Clear();
	}

	/// <summary>
	/// Get a full serialized data update for a local snapshot state.
	/// </summary>
	public byte[] GetFullSnapshotData( LocalSnapshotState state )
	{
		using var bs = WriteSnapshot( state, state.Entries );
		return bs.ToArray();
	}

	/// <summary>
	/// The object's id in <see cref="GetFullSnapshotData"/>.
	/// </summary>
	internal static Guid ReadObjectId( byte[] snapshotData ) => MemoryMarshal.Read<Guid>( snapshotData );

	/// <summary>
	/// The object's snapshot version in <see cref="GetFullSnapshotData"/>, after its id.
	/// </summary>
	internal static ushort ReadVersion( byte[] snapshotData ) => BinaryPrimitives.ReadUInt16LittleEndian( snapshotData.AsSpan( 16 ) );

	/// <summary>
	/// A <see cref="InternalMessageType.DeltaSnapshot"/> of these entries.
	/// </summary>
	ByteStream WriteSnapshot( LocalSnapshotState local, List<LocalSnapshotState.Entry> entries )
	{
		// Object id, version, snapshot id, send time, then the entries
		var size = 16 + 2 + 4 + 8 + 5;
		foreach ( var entry in entries )
			size += 5 + 5 + (entry.Value?.Length ?? 0);

		var writer = ByteStream.Create( size );
		writer.Write( local.ObjectId );
		writer.Write( local.Version );
		writer.Write( local.SnapshotId );
		writer.Write( _packedTime );
		WriteEntryData( ref writer, local, entries );

		return writer;
	}
}
