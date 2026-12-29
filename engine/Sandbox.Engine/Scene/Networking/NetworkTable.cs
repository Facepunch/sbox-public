using Sandbox.Engine;
using System.Collections;
using System.Reflection;
using Sandbox;

namespace Sandbox.Network;

internal class NetworkTable : IDisposable
{
	private readonly INetworkWakeable _wakeParent;

	public NetworkTable( INetworkWakeable wakeParent = null )
	{
		_wakeParent = wakeParent;
	}

	/// <summary>
	/// Internal flag set while reading changes. Useful when you want to force
	/// something to be set when we otherwise wouldn't have permission to.
	/// </summary>
	internal static bool IsReadingChanges { get; private set; }

	/// <summary>
	/// When the values being read from a snapshot were taken, on our clock. NaN outside of reading one.
	/// </summary>
	internal static double ReadTime { get; private set; } = double.NaN;

	public class Entry : INetworkProxy, INetworkWakeable
	{
		// We're making all of these fields because they're accessed on an extremely hot path.
		// Being properties, the extra method call stacks up a lot when you have thousands and
		// thousands of entries. It doesn't really matter though, this API is not public.
		public Type TargetType;
		public string DebugName;
		public bool NeedsQuery;

		/// <summary>
		/// Whether changes can only be found by querying this entry. Network containers wake their
		/// object when they change, so they're only queried when capturing a snapshot.
		/// </summary>
		public bool IsPolled;

		/// <summary>
		/// Only the host writes it, whoever owns the object.
		/// </summary>
		public bool FromHost;

		public Func<Connection, bool> ControlCondition = _ => true;
		public Func<object> GetValue;
		public Action<object> SetValue;
		public int HashCodeValue;
		public bool IsSerializerType;
		public bool IsDeltaSnapshotType;
		public bool IsReliableType;
		public bool IsDirty;
		public byte[] Serialized;
		// The last serialized bytes, kept when the value changes so a same size value can reuse the array
		public byte[] SerializedBuffer;
		public INetworkProperty InitializedProperty;
		public int Slot;
		public ListHasher ListHasher;
		public TypedAccess Typed;
		private INetworkWakeable _parent;

		bool INetworkProxy.IsProxy => !HasControl( Connection.Local );

		/// <summary>
		/// Whether the specified <see cref="Connection"/> has control of this entry.
		/// </summary>
		public bool HasControl( Connection c )
		{
			return ControlCondition?.Invoke( c ) ?? true;
		}

		/// <summary>
		/// Whether we (our local <see cref="Connection"/>) have control of this entry.
		/// </summary>
		/// <returns></returns>
		public bool HasControl()
		{
			return HasControl( Connection.Local );
		}

		internal void Init( int slot, INetworkWakeable parent )
		{
			_parent = parent;
			Slot = slot;
			var explicitQuery = NeedsQuery;
			IsPolled = explicitQuery;

			if ( TargetType is null ) return;

			var isListType = TargetType.IsAssignableTo( typeof( IList ) );
			var isDictionaryType = TargetType.IsAssignableTo( typeof( IDictionary ) );

			IsDeltaSnapshotType = TargetType.IsAssignableTo( typeof( INetworkDeltaSnapshot ) );
			IsReliableType = !IsDeltaSnapshotType && TargetType.IsAssignableTo( typeof( INetworkReliable ) );
			IsSerializerType = TargetType.IsAssignableTo( typeof( INetworkSerializer ) );
			NeedsQuery |= (isListType || isDictionaryType || IsSerializerType);

			if ( !explicitQuery && NeedsQuery )
				IsPolled = !TargetType.IsAssignableTo( typeof( INetworkProperty ) );

			var elementType = TargetType.IsArray ? TargetType.GetElementType()
				: TargetType.IsGenericType && TargetType.GetGenericTypeDefinition() == typeof( List<> ) ? TargetType.GetGenericArguments()[0]
				: null;

			if ( elementType is { IsValueType: true } )
				ListHasher = (ListHasher)Activator.CreateInstance( typeof( ListHasher<> ).MakeGenericType( elementType ) );
		}

		void INetworkWakeable.MarkDirty()
		{
			_parent?.MarkDirty();
		}
	}

	/// <summary>
	/// Hashes lists and arrays of value types without boxing every element.
	/// </summary>
	internal abstract class ListHasher
	{
		public abstract bool TryHash( object value, out int hash );
	}

	internal sealed class ListHasher<T> : ListHasher
	{
		public override bool TryHash( object value, out int hash )
		{
			ReadOnlySpan<T> items;

			if ( value is List<T> list )
				items = global::System.Runtime.InteropServices.CollectionsMarshal.AsSpan( list );
			else if ( value is T[] array )
				items = array;
			else
			{
				hash = default;
				return false;
			}

			HashCode hc = default;
			hc.Add( items.Length );

			foreach ( var item in items )
				hc.Add( PlainValue<T>.HashesBytes ? HashBytes( item ) : item?.GetHashCode() ?? 0 );

			hash = hc.ToHashCode();
			return true;
		}
	}

	private readonly Dictionary<int, Entry> _entries = new();
	private readonly List<Entry> _reliableEntries = [];
	private readonly List<Entry> _snapshotEntries = [];
	private readonly List<Entry> _queryEntries = [];
	private int _pollEntryCount;

	public bool IsEmpty => _entries.Count == 0;

	/// <summary>
	/// Do we have any pending changes for entries we control?
	/// </summary>
	public bool HasAnyChanges
	{
		get
		{
			foreach ( var (_, entry) in _entries )
			{
				if ( entry.IsDirty && entry.HasControl() )
					return true;
			}

			return false;
		}
	}

	/// <summary>
	/// Do we have any pending reliable changes for entries we control?
	/// </summary>
	public bool HasReliableChanges()
	{
		for ( var i = 0; i < _reliableEntries.Count; i++ )
		{
			var entry = _reliableEntries[i];

			if ( !entry.IsDirty )
				continue;

			if ( entry.HasControl() )
				return true;
		}

		return false;
	}

	public void Dispose()
	{
		_reliableEntries.Clear();
		_snapshotEntries.Clear();
		_queryEntries.Clear();
		_pollEntryCount = 0;
		_entries.Clear();
	}

	/// <summary>
	/// Unregister a variable assigned to a slot id.
	/// </summary>
	/// <param name="slot"></param>
	public void Unregister( int slot )
	{
		if ( _entries.TryGetValue( slot, out var existing ) && existing.IsPolled )
			_pollEntryCount--;

		_snapshotEntries.RemoveAll( e => e.Slot == slot );
		_reliableEntries.RemoveAll( e => e.Slot == slot );
		_queryEntries.RemoveAll( e => e.Slot == slot );
		_entries.Remove( slot );
	}

	/// <summary>
	/// Register a variable assigned to a slot id.
	/// </summary>
	public void Register( int slot, Entry entry )
	{
		// Do nothing if we already have an entry in this slot.
		if ( !_entries.TryAdd( slot, entry ) )
			return;

		var requestedQuery = entry.NeedsQuery;
		try
		{
			entry.Init( slot, _wakeParent );
			UpdateSlotHash( entry, entry.GetValue() );
		}
		catch
		{
			// The getter can look up its own slot. Release it if initialization fails so a refresh can retry.
			entry.NeedsQuery = requestedQuery;
			if ( _entries.TryGetValue( slot, out var registered ) && registered == entry )
				_entries.Remove( slot );

			throw;
		}

		entry.IsDirty = true;

		if ( entry.IsReliableType )
			_reliableEntries.Add( entry );
		else
			_snapshotEntries.Add( entry );

		if ( entry.NeedsQuery )
		{
			_queryEntries.Add( entry );

			if ( entry.IsPolled )
				_pollEntryCount++;
		}
	}

	/// <summary>
	/// Get a variable from a slot id.
	/// </summary>
	public object GetValue( int slot )
	{
		return !_entries.TryGetValue( slot, out var v ) ? default : v.GetValue();
	}

	/// <summary>
	/// Does a variable with the specified slot exist?
	/// </summary>
	public bool IsRegistered( int slot )
	{
		return _entries.ContainsKey( slot );
	}

	/// <summary>
	/// Do we have control over the value for a specific slot id?
	/// </summary>
	public bool HasControl( int slot )
	{
		return _entries.TryGetValue( slot, out var v ) && v.HasControl();
	}

	/// <summary>
	/// Update the hash for a specific entry.
	/// </summary>
	private bool UpdateSlotHash( Entry entry, object value )
	{
		if ( value is INetworkProperty property && !ReferenceEquals( entry.InitializedProperty, property ) )
		{
			property.Init( entry.Slot, entry );
			entry.InitializedProperty = property;
		}
		else if ( value is not INetworkProperty )
		{
			entry.InitializedProperty = null;
		}

		if ( value is INetworkSerializer serializer )
		{
			if ( !serializer.HasChanges )
				return false;

			entry.Serialized = null;
			entry.IsDirty = true;
			return true;
		}

		if ( entry.ListHasher is null || !entry.ListHasher.TryHash( value, out var hash ) )
			hash = ToHashCode( value );

		return SetHash( entry, hash );
	}

	private static bool SetHash( Entry entry, int hashValue )
	{
		if ( entry.HashCodeValue == hashValue )
			return false;

		entry.HashCodeValue = hashValue;
		entry.Serialized = null;
		entry.IsDirty = true;
		return true;
	}

	/// <summary>
	/// Update the hash for a specific slot id.
	/// </summary>
	public bool UpdateSlotHash( int slot, object value )
	{
		if ( !_entries.TryGetValue( slot, out var v ) )
			return false;

		return UpdateSlotHash( v, value );
	}

	/// <summary>
	/// Update the hash for a specific slot id without boxing plain value types.
	/// </summary>
	public bool UpdateSlotHash<T>( int slot, T value )
	{
		if ( !PlainValue<T>.IsPlain )
		{
			return UpdateSlotHash( slot, (object)value );
		}

		if ( !_entries.TryGetValue( slot, out var v ) )
			return false;

		// Same hash as ToHashCode gives the boxed value
		return SetHash( v, HashValue( value ) );
	}

	/// <summary>
	/// Reads and writes an entry's value as its own type, so plain values aren't boxed on every update.
	/// </summary>
	internal abstract class TypedAccess
	{
		public abstract void Read( Entry entry, ref ByteStream bs );
		public abstract void Write( ref ByteStream bs );

		/// <summary>
		/// For an instance property of a plain value type with a getter and a setter, otherwise null.
		/// </summary>
		public static TypedAccess Create( object instance, PropertyInfo property )
		{
			if ( property.GetMethod is not { IsStatic: false } || property.SetMethod is not { IsStatic: false } )
				return null;

			var type = property.PropertyType;
			if ( type == typeof( Vector3 ) && property.IsDefined( typeof( QuantizedSyncAttribute ) ) )
				return new HalfVector3Access( instance, property );

			if ( !IsPlain( type ) )
				return null;

			if ( !Factories.TryGetValue( type, out var factory ) )
			{
				factory = typeof( TypedAccess ).GetMethod( nameof( CreateTyped ), BindingFlags.NonPublic | BindingFlags.Static )
					.MakeGenericMethod( type )
					.CreateDelegate<Func<object, PropertyInfo, TypedAccess>>();

				Factories.AddOrUpdate( type, factory );
			}

			return factory( instance, property );
		}

		// Weak, so game types it was made for don't outlive a hotload
		[SkipHotload] static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, Func<object, PropertyInfo, TypedAccess>> Factories = new();

		static TypedAccess CreateTyped<T>( object instance, PropertyInfo property ) => new TypedAccess<T>( instance, property );
	}

	sealed class TypedAccess<T> : TypedAccess
	{
		readonly Func<T> _get;
		readonly Action<T> _set;

		public TypedAccess( object instance, PropertyInfo property )
		{
			_get = property.GetMethod.CreateDelegate<Func<T>>( instance );
			_set = property.SetMethod.CreateDelegate<Action<T>>( instance );
		}

		public override void Read( Entry entry, ref ByteStream bs )
		{
			var value = GlobalContext.Current.TypeLibrary.FromBytes<T>( ref bs );
			if ( EqualityComparer<T>.Default.Equals( _get(), value ) )
				return;

			// Same hash as ToHashCode gives the boxed value
			SetHash( entry, HashValue( value ) );
			_set( value );
		}

		public override void Write( ref ByteStream bs ) => GlobalContext.Current.TypeLibrary.ToBytes( _get(), ref bs );
	}

	sealed class HalfVector3Access : TypedAccess
	{
		readonly Func<Vector3> _get;
		readonly Action<Vector3> _set;

		public HalfVector3Access( object instance, PropertyInfo property )
		{
			_get = property.GetMethod.CreateDelegate<Func<Vector3>>( instance );
			_set = property.SetMethod.CreateDelegate<Action<Vector3>>( instance );
		}

		public override void Read( Entry entry, ref ByteStream bs )
		{
			var value = SnapshotWire.ReadHalfVector3( ref bs );
			if ( EqualityComparer<Vector3>.Default.Equals( _get(), value ) )
				return;

			SetHash( entry, HashValue( value ) );
			_set( value );
		}

		public override void Write( ref ByteStream bs ) => SnapshotWire.WriteHalfVector3( ref bs, _get() );
	}

	// A value type that's hashed and compared as itself, not a network property, serializer or collection
	static bool IsPlain( Type type ) => type.IsValueType
		&& !type.IsAssignableTo( typeof( INetworkProperty ) )
		&& !type.IsAssignableTo( typeof( INetworkSerializer ) )
		&& !type.IsAssignableTo( typeof( IList ) )
		&& !type.IsAssignableTo( typeof( IDictionary ) );

	private static class PlainValue<T>
	{
		public static readonly bool IsPlain = NetworkTable.IsPlain( typeof( T ) );
		public static readonly bool HashesBytes = UsesDefaultHash( typeof( T ) );
		public static readonly bool ReflectionEquality = IsPlain && HashesBytes && !typeof( T ).IsAssignableTo( typeof( IEquatable<T> ) )
			&& typeof( T ).GetMethod( nameof( Equals ), [typeof( object )] )?.DeclaringType == typeof( ValueType );
	}

	/// <summary>
	/// A struct compared field by field through reflection, which boxes both values. Its hash already tells
	/// whether it changed, so setters can skip comparing.
	/// </summary>
	internal static bool HasReflectionEquality<T>() => PlainValue<T>.ReflectionEquality;

	// The default struct hash only looks at the first field, so a change to any other field would go unnoticed
	static bool UsesDefaultHash( Type type )
	{
		// A nullable struct hashes through its value
		type = Nullable.GetUnderlyingType( type ) ?? type;
		return type.IsValueType && type.GetMethod( nameof( GetHashCode ), Type.EmptyTypes )?.DeclaringType == typeof( ValueType );
	}

	[SkipHotload] static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, object> DefaultHashTypes = new();
	static readonly object HashesBytes = new();
	static readonly object HashesItself = new();

	static int HashValue<T>( T value ) => PlainValue<T>.HashesBytes ? HashBytes( value ) : HashCode.Combine( value );

	/// <summary>
	/// Hash what would be sent, the same for a value and its box.
	/// </summary>
	static int HashBytes<T>( T value )
	{
		var bs = ByteStream.Create( 256 );

		try
		{
			GlobalContext.Current.TypeLibrary.ToBytes( value, ref bs );

			HashCode hc = default;
			hc.AddBytes( bs.ToSpan() );
			return hc.ToHashCode();
		}
		catch
		{
			// Can't be sent either, writing the snapshot reports it
			return HashCode.Combine( value );
		}
		finally
		{
			bs.Dispose();
		}
	}

	private static int ToHashCode( object value )
	{
		if ( value is IList list )
		{
			HashCode hc = default;

			hc.Add( list.Count );
			for ( var i = 0; i < list.Count; i++ )
			{
				hc.Add( HashElement( list[i] ) );
			}

			return hc.ToHashCode();
		}

		if ( value is IDictionary dictionary )
		{
			HashCode hc = default;

			hc.Add( dictionary.Count );
			foreach ( DictionaryEntry item in dictionary )
			{
				hc.Add( HashCode.Combine( HashElement( item.Key ), HashElement( item.Value ) ) );
			}

			return hc.ToHashCode();
		}

		if ( HashesItsBytes( value ) )
			return HashBytes( value );

		return HashCode.Combine( value );
	}

	static bool HashesItsBytes( object value ) => value is not null && value.GetType().IsValueType
		&& DefaultHashTypes.GetValue( value.GetType(), static t => UsesDefaultHash( t ) ? HashesBytes : HashesItself ) == HashesBytes;

	// Collection elements too: a struct with the default hash would miss changes after its first field
	static int HashElement( object value ) => HashesItsBytes( value ) ? HashBytes( value ) : value?.GetHashCode() ?? 0;

	/// <summary>
	/// Set a variable from a slot id.
	/// </summary>
	public void SetValue( int slot, object value )
	{
		if ( !_entries.TryGetValue( slot, out var entry ) )
			return;

		try
		{
			var oldValue = entry.GetValue();

			if ( Equals( oldValue, value ) )
				return;

			UpdateSlotHash( slot, value );
			entry.SetValue( value );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Error when setting value {entry.DebugName} - {e.Message}" );
		}
	}

	/// <summary>
	/// Write supported snapshot variables serialized to the specified dictionary.
	/// </summary>
	/// <param name="snapshot"></param>
	internal void WriteSnapshotState( LocalSnapshotState snapshot )
	{
		var localConnection = Connection.Local;

		for ( var i = 0; i < _snapshotEntries.Count; i++ )
		{
			var entry = _snapshotEntries[i];

			if ( !entry.HasControl( localConnection ) )
				continue;

			if ( entry.IsDeltaSnapshotType )
			{
				var value = entry.GetValue() as INetworkDeltaSnapshot;
				value?.WriteSnapshotState( entry.Slot, snapshot );
				continue;
			}

			if ( entry.Serialized is not null )
				continue;

			var bs = ByteStream.Create( 4096 );

			try
			{
				WriteEntryToStream( entry, ref bs );
				var span = bs.ToSpan();

				// Most values keep their size: write over the previous bytes instead of allocating. The snapshot
				// state holds this array and hashes the new bytes, sent packets only remember change numbers.
				if ( entry.SerializedBuffer is not { } buffer || buffer.Length != span.Length )
					entry.SerializedBuffer = buffer = new byte[span.Length];

				span.CopyTo( buffer );
				entry.Serialized = buffer;
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when getting value {entry.DebugName} - {e.Message}" );
				continue;
			}
			finally
			{
				bs.Dispose();
			}

			snapshot.AddSerialized( entry.Slot, entry.Serialized );

			NetworkDebugSystem.Current?.TrackSync( entry.DebugName, entry.Serialized.Length, outbound: true );
		}
	}

	/// <summary>
	/// Read and apply any variables from the provided snapshot.
	/// </summary>
	/// <param name="source"></param>
	/// <param name="snapshot"></param>
	internal void ReadSnapshot( Connection source, DeltaSnapshot snapshot )
	{
		foreach ( var entry in _snapshotEntries )
		{
			if ( !entry.IsDeltaSnapshotType )
				continue;

			// The connection sending us this can't modify it!
			if ( !entry.HasControl( source ) )
				continue;

			var value = entry.GetValue() as INetworkDeltaSnapshot;
			value?.ReadSnapshot( entry.Slot, snapshot );
		}

		foreach ( var kv in snapshot.Entries )
		{
			var slot = kv.Slot;
			var serialized = kv.Value;

			if ( !_entries.TryGetValue( slot, out var entry ) )
				continue;

			// The connection sending us this can't modify it!
			if ( !entry.HasControl( source ) )
				continue;

			if ( entry.IsReliableType || entry.IsDeltaSnapshotType )
				continue;

			var bs = ByteStream.CreateReader( serialized.Span );

			try
			{
				IsReadingChanges = true;
				ReadTime = snapshot.Time;
				ReadEntryFromStream( slot, entry, ref bs );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when reading value {entry.DebugName} - {e.Message}" );
			}
			finally
			{
				IsReadingChanges = false;
				ReadTime = double.NaN;

				// We're never dirty if we just had our value read.
				entry.IsDirty = false;
				bs.Dispose();
			}

			NetworkDebugSystem.Current?.TrackSync( entry.DebugName, serialized.Length, outbound: false, source );
		}
	}

	/// <summary>
	/// Write all reliable variables to the provided <see cref="ByteStream"/>.
	/// </summary>
	/// <param name="data"></param>
	public void WriteAllReliable( ref ByteStream data )
	{
		var container = ByteStream.Create( 32 );
		var count = 0;

		foreach ( var entry in _reliableEntries )
		{
			var bs = ByteStream.Create( 32 );

			try
			{
				WriteEntryToStream( entry, ref bs );

				container.Write( entry.Slot );
				container.Write( bs.Length );

				if ( bs.Length > 0 )
					container.Write( bs );

				count++;

				NetworkDebugSystem.Current?.TrackSync( entry.DebugName, bs.Length, outbound: true );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when getting value {entry.DebugName} - {e.Message}" );
			}
			finally
			{
				bs.Dispose();
			}
		}

		data.Write( count );

		if ( count > 0 )
		{
			data.Write( container.Length );
			data.Write( container );
		}

		container.Dispose();
	}

	/// <summary>
	/// Write all variables to the provided <see cref="ByteStream"/>.
	/// </summary>
	/// <param name="data"></param>
	public void WriteAll( ref ByteStream data )
	{
		var container = ByteStream.Create( 32 );
		var count = 0;

		foreach ( var (slot, entry) in _entries )
		{
			var bs = ByteStream.Create( 32 );

			try
			{
				WriteEntryToStream( entry, ref bs );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when getting value {entry.DebugName} - {e.Message}" );
			}
			finally
			{
				container.Write( slot );
				container.Write( bs.Length );

				if ( bs.Length > 0 )
					container.Write( bs );

				bs.Dispose();

				count++;
			}
		}

		data.Write( count );

		if ( count > 0 )
		{
			data.Write( container.Length );
			data.Write( container );
		}

		container.Dispose();
	}

	/// <summary>
	/// Write an entry to the specified <see cref="ByteStream"/>.
	/// </summary>
	/// <param name="entry"></param>
	/// <param name="bs"></param>
	/// <param name="onlyWriteChanges"></param>
	private void WriteEntryToStream( Entry entry, ref ByteStream bs, bool onlyWriteChanges = false )
	{
		if ( entry.Typed is { } typed )
		{
			typed.Write( ref bs );
			return;
		}

		var value = entry.GetValue();
		if ( entry.IsSerializerType )
		{
			if ( value is INetworkSerializer custom )
			{
				bs.Write( true );

				if ( onlyWriteChanges )
					custom.WriteChanged( ref bs );
				else
					custom.WriteAll( ref bs );
			}
			else
			{
				bs.Write( false );
			}
		}
		else
		{
			GlobalContext.Current.TypeLibrary.ToBytes( value, ref bs );
		}
	}

	/// <summary>
	/// Write any changes to the provided <see cref="ByteStream"/> for entries that must be sent reliably. Calling this will clear the changes.
	/// </summary>
	/// <param name="data"></param>
	public void WriteReliableChanged( ref ByteStream data )
	{
		var container = ByteStream.Create( 2048 );
		var count = 0;

		foreach ( var entry in _reliableEntries )
		{
			if ( !entry.IsDirty || !entry.HasControl() )
				continue;

			var bs = ByteStream.Create( 2048 );

			try
			{
				WriteEntryToStream( entry, ref bs, true );

				container.Write( entry.Slot );
				container.Write( bs.Length );

				if ( bs.Length > 0 )
					container.Write( bs );

				count++;

				NetworkDebugSystem.Current?.TrackSync( entry.DebugName, bs.Length, outbound: true );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when getting value {entry.DebugName} - {e.Message}" );
			}
			finally
			{
				entry.IsDirty = false;
				bs.Dispose();
			}
		}

		data.Write( count );

		if ( count > 0 )
		{
			data.Write( container.Length );
			data.Write( container );
		}

		container.Dispose();
	}

	/// <summary>
	/// Write any changes to the provided <see cref="ByteStream"/>. Calling this will clear the changes.
	/// </summary>
	/// <param name="data"></param>
	public void WriteChanged( ref ByteStream data )
	{
		var container = ByteStream.Create( 32 );
		var count = 0;

		foreach ( var (slot, entry) in _entries )
		{
			if ( !entry.IsDirty || !entry.HasControl() )
				continue;

			var bs = ByteStream.Create( 32 );

			try
			{
				WriteEntryToStream( entry, ref bs, true );

				container.Write( slot );
				container.Write( bs.Length );

				if ( bs.Length > 0 )
					container.Write( bs );

				count++;

				NetworkDebugSystem.Current?.TrackSync( entry.DebugName, bs.Length, outbound: true );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when getting value {entry.DebugName} - {e.Message}" );
			}
			finally
			{
				entry.IsDirty = false;
				bs.Dispose();
			}
		}

		data.Write( count );

		if ( count > 0 )
		{
			data.Write( container.Length );
			data.Write( container );
		}

		container.Dispose();
	}

	public delegate bool ReadFilter( int slot, Entry entry );

	/// <summary>
	/// Read and apply any variables from the provided <see cref="ByteStream"/>.
	/// </summary>
	public void Read( ref ByteStream reader, ReadFilter filter = null, Connection source = null )
	{
		var count = reader.Read<int>();
		if ( count <= 0 ) return;

		var containerCount = reader.Read<int>();
		if ( containerCount <= 0 ) return;

		var container = reader.ReadByteStream( containerCount );

		for ( var i = 0; i < count; i++ )
		{
			var slot = container.Read<int>();
			var length = container.Read<int>();

			if ( length <= 0 )
				continue;

			var bs = container.ReadByteStream( length );

			if ( !_entries.TryGetValue( slot, out var entry ) )
			{
				// It might be valid that we don't have a variable in this slot (we haven't had a network refresh yet.)
				bs.Dispose();
				continue;
			}

			if ( filter is not null && !filter.Invoke( slot, entry ) )
			{
				// We aren't allowed to make changes to the value in this slot right now.
				bs.Dispose();
				continue;
			}

			try
			{
				IsReadingChanges = true;
				ReadEntryFromStream( slot, entry, ref bs );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when reading value {entry.DebugName} - {e.Message}" );
			}
			finally
			{
				IsReadingChanges = false;

				// We're never dirty if we just had our value read.
				entry.IsDirty = false;
				bs.Dispose();
			}

			NetworkDebugSystem.Current?.TrackSync( entry.DebugName, length, outbound: false, source );
		}

		container.Dispose();
	}

	private void ReadEntryFromStream( int slot, Entry entry, ref ByteStream bs )
	{
		if ( entry.IsSerializerType )
		{
			var isValid = bs.Read<bool>();

			if ( isValid )
			{
				var value = entry.GetValue();

				if ( value is not INetworkSerializer custom )
				{
					custom = Activator.CreateInstance( entry.TargetType ) as INetworkSerializer;
					SetValue( slot, custom );
				}

				custom?.Read( ref bs );
			}
			else
			{
				SetValue( slot, null );
			}
		}
		else if ( entry.Typed is { } typed )
		{
			typed.Read( entry, ref bs );
		}
		else
		{
			var value = GlobalContext.Current.TypeLibrary.FromBytes( ref bs, entry.TargetType );
			SetValue( slot, value );
		}
	}

	/// <summary>
	/// Whether any entries can only be found to have changed by polling them.
	/// </summary>
	public bool HasPollEntries => _pollEntryCount > 0;

	/// <summary>
	/// Whether this peer controls an entry that can only be found to have changed by polling it.
	/// Objects with these never go dormant, because nothing else would notice the change.
	/// </summary>
	public bool HasControlledPollEntries()
	{
		if ( _pollEntryCount == 0 )
			return false;

		foreach ( var entry in _queryEntries )
		{
			if ( entry.IsPolled && entry.HasControl() )
				return true;
		}

		return false;
	}

	/// <summary>
	/// If any properties are "query" types, we'll copy the new values to ourselves
	/// and mark as changed, if changed. Returns true when a value changed, even if already dirty.
	/// </summary>
	public bool QueryValues( bool onlyReliableEntries = false )
	{
		var anyChanged = false;

		for ( var i = 0; i < _queryEntries.Count; i++ )
		{
			var entry = _queryEntries[i];

			if ( onlyReliableEntries && !entry.IsReliableType )
				continue;

			if ( !entry.HasControl() )
				continue;

			try
			{
				anyChanged |= UpdateSlotHash( entry, entry.GetValue() );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when getting value {entry.DebugName} - {e.Message}" );
			}
		}

		return anyChanged;
	}
}
