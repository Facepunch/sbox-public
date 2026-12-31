using Sandbox.Engine;
using Sandbox.Network;

namespace Sandbox;

/// <summary>
/// A network table that can be used with <see cref="SyncAttribute">[Sync]</see>. It will be serialized
/// fully for clients when they first need it, and then it will be sent as delta snapshots when individual
/// entries change.
/// </summary>
internal class NetworkTable<T> : INetworkDeltaSnapshot, INetworkProperty, INetworkSerializer
{
	protected Dictionary<int, byte[]> Serialized { get; set; } = new();
	protected Dictionary<int, T> Table { get; set; } = new();

	protected byte[] SerializedKeys { get; set; }
	protected HashSet<int> Keys { get; set; } = new();

	// Keys added since SerializedKeys was written: it's written again when a snapshot needs it, not once per key
	bool _keysDirty;

	private bool CanWriteChanges() => !Parent?.IsProxy ?? true;
	private readonly Dictionary<int, int> _subSlotHashes = new();
	private HashSet<int> KeysToRemove { get; set; } = [];

	protected int _parentSlot;
	protected int _keysHash;

	/// <summary>
	/// Read-only access for all entries in the network table.
	/// </summary>
	public IReadOnlyDictionary<int, T> Entries => Table;

	/// <summary>
	/// Enumerate the entries without boxing the dictionary enumerator.
	/// </summary>
	public Dictionary<int, T>.Enumerator GetEnumerator() => Table.GetEnumerator();

	/// <summary>
	/// Clear the network table.
	/// </summary>
	public void Clear()
	{
		if ( !CanWriteChanges() )
			return;

		var hadEntries = Table.Count > 0 || Keys.Count > 0;

		InternalClear();

		if ( hadEntries && Parent is INetworkWakeable networkWakeable )
			networkWakeable.MarkDirty();
	}

	void InternalClear()
	{
		_subSlotHashes.Clear();
		SerializedKeys = [];
		_keysDirty = false;
		Table.Clear();
		Serialized.Clear();
		Keys.Clear();

		OnCleared();
	}

	/// <summary>
	/// Set the value of an entry in the specified slot.
	/// </summary>
	public void Set( int slot, T value )
	{
		if ( EqualityComparer<T>.Default.Equals( Get( slot ), value ) )
			return;

		if ( !CanWriteChanges() || !IsValidValue( value ) )
			return;

		Serialized.Remove( slot );
		Table[slot] = value;

		if ( Parent is INetworkWakeable networkWakeable )
			networkWakeable.MarkDirty();

		if ( !Keys.Add( slot ) )
			return;

		_keysDirty = true;
		UpdateSubSlotHash( slot );
	}

	/// <summary>
	/// Get the value of an entry in the specified slot.
	/// </summary>
	public T Get( int slot )
	{
		return Table.GetValueOrDefault( slot );
	}

	/// <summary>
	/// Get the serialized value of an entry, serializing it only when it changed since last time.
	/// </summary>
	private byte[] GetSerialized( int key )
	{
		if ( Serialized.TryGetValue( key, out var bytes ) )
			return bytes;

		bytes = GlobalContext.Current.TypeLibrary.ToBytes( Table[key] );
		Serialized[key] = bytes;
		return bytes;
	}

	void WriteSerializedKeys()
	{
		using var bs = ByteStream.Create( 1024 );
		bs.Write( Keys.Count );

		foreach ( var key in Keys )
		{
			bs.Write( key );
		}

		SerializedKeys = bs.ToArray();
		_keysDirty = false;
	}

	void UpdateSubSlotHash( int slot )
	{
		if ( _parentSlot == 0 )
			return;

		_subSlotHashes[slot] = $"{_parentSlot}.{slot}".FastHash();
	}

	void ReadSerializedKeys( byte[] data )
	{
		if ( data.Length == 0 )
		{
			SerializedKeys = data;
			Keys.Clear();
			return;
		}

		using var reader = ByteStream.CreateReader( data );
		var count = reader.Read<int>();

		Keys.Clear();

		for ( var i = 0; i < count; i++ )
		{
			Keys.Add( reader.Read<int>() );
		}

		SerializedKeys = data;
	}

	private INetworkProxy Parent { get; set; }

	void INetworkProperty.Init( int slot, INetworkProxy parent )
	{
		Parent = parent;

		_parentSlot = slot;
		_keysHash = $"{slot}.keys".FastHash();

		foreach ( var key in Keys )
		{
			_subSlotHashes[key] = $"{slot}.{key}".FastHash();
		}

		OnInit( slot );
	}

	protected virtual void WriteSnapshot( int slot, LocalSnapshotState snapshot )
	{
		foreach ( var key in Table.Keys )
		{
			var subSlot = _subSlotHashes.GetValueOrDefault( key );

			if ( subSlot == 0 )
			{
				subSlot = $"{_parentSlot}.{key}".FastHash();
				_subSlotHashes[key] = subSlot;
			}

			snapshot.AddSerialized( subSlot, GetSerialized( key ) );
		}
	}

	void INetworkDeltaSnapshot.WriteSnapshotState( int slot, LocalSnapshotState snapshot )
	{
		if ( _keysDirty )
			WriteSerializedKeys();

		if ( SerializedKeys is not null )
		{
			snapshot.AddSerialized( _keysHash, SerializedKeys );
			snapshot.Lookup[_keysHash].SendWithChanges = true;
		}

		WriteSnapshot( slot, snapshot );
	}

	protected virtual bool IsValidValue( in T value ) => true;

	protected virtual void ReadSnapshot( int slot, DeltaSnapshot snapshot )
	{
		foreach ( var key in Keys )
		{
			var subSlot = _subSlotHashes.GetValueOrDefault( key );

			if ( subSlot == 0 )
			{
				subSlot = $"{_parentSlot}.{key}".FastHash();
				_subSlotHashes[key] = subSlot;
			}

			if ( !snapshot.TryGetValue<T>( subSlot, out var value ) || !IsValidValue( value ) )
				continue;

			// Received values only live as long as their message
			Serialized[key] = snapshot.Lookup[subSlot].Value.ToArray();
			Table[key] = value;
		}
	}

	void INetworkDeltaSnapshot.ReadSnapshot( int slot, DeltaSnapshot snapshot )
	{
		if ( snapshot.Lookup.TryGetValue( _keysHash, out var keys ) )
		{
			ReadSerializedKeys( keys.Value.ToArray() );
		}

		ReadSnapshot( slot, snapshot );

		PruneRemovedEntries();
	}

	void PruneRemovedEntries()
	{
		foreach ( var entry in Table.Where( entry => !Keys.Contains( entry.Key ) ) )
		{
			KeysToRemove.Add( entry.Key );
		}

		if ( KeysToRemove.Count == 0 )
			return;

		foreach ( var key in KeysToRemove )
		{
			OnKeyRemoved( key );
			_subSlotHashes.Remove( key );
			Serialized.Remove( key );
			Table.Remove( key );
		}

		KeysToRemove.Clear();
	}

	void INetworkSerializer.WriteChanged( ref ByteStream data )
	{

	}

	void INetworkSerializer.WriteAll( ref ByteStream data )
	{
		data.Write( Table.Count );

		foreach ( var key in Table.Keys )
		{
			var bytes = GetSerialized( key );
			data.Write( key );
			data.Write( bytes.Length );
			data.Write( bytes );
		}
	}

	void INetworkSerializer.Read( ref ByteStream data )
	{
		var count = data.Read<int>();

		// This is a complete table, including when a refresh replaces a nonempty one.
		// Old keys and their derived caches must not survive the new snapshot.
		InternalClear();

		if ( count <= 0 )
			return;

		for ( var i = 0; i < count; i++ )
		{
			var key = data.Read<int>();
			var byteCount = data.Read<int>();
			data.EnsureCanRead( byteCount );

			var bytes = new byte[byteCount];
			data.Read( bytes, 0, byteCount );

			var value = GlobalContext.Current.TypeLibrary.FromBytes<T>( bytes );

			// A later delta can supply a valid value for this key without sending the key list again.
			if ( Keys.Add( key ) )
				UpdateSubSlotHash( key );

			if ( !IsValidValue( value ) ) continue;

			Serialized[key] = bytes;
			Table[key] = value;
		}

		WriteSerializedKeys();
	}

	/// <summary>
	/// Called when initialized from a parent network table.
	/// </summary>
	/// <param name="parentSlot"></param>
	protected virtual void OnInit( int parentSlot )
	{

	}

	/// <summary>
	/// Called whenever a key is removed from the table.
	/// </summary>
	protected virtual void OnKeyRemoved( int key )
	{

	}

	/// <summary>
	/// Called when the network table is cleared.
	/// </summary>
	protected virtual void OnCleared()
	{

	}

	bool INetworkSerializer.HasChanges => false;
}
