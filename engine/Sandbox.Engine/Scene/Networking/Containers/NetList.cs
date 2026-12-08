using Sandbox.Engine;
using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace Sandbox;

/// <summary>
/// Describes a change to a <see cref="NetListChangeEvent{T}"/> which is passed to
/// <see cref="NetList{T}.OnChanged"/> whenever its contents change.
/// </summary>
public struct NetListChangeEvent<T>
{
	public NotifyCollectionChangedAction Type { get; set; }
	public int Index { get; set; }
	public int MovedIndex { get; set; }
	public T NewValue { get; set; }
	public T OldValue { get; set; }
}

/// <summary>
/// A networkable list for use with the <see cref="SyncAttribute"/> and <see cref="HostSyncAttribute"/>. Only changes will be
/// networked instead of sending the whole list every time, so it's more efficient.
/// <br/>
/// <para>
/// <b>Example usage:</b>
/// <code>
/// public class MyComponent : Component
/// {
///		[Sync] public NetList&lt;int&gt; MyIntegerList { get; set; } = new();
///		<br/>
///		public void AddNumber( int number )
///		{
///			if ( IsProxy ) return;
///			MyIntegerList.Add( number );
///		}
/// }
/// </code>
/// </para>
/// </summary>
[Expose]
public sealed class NetList<T> : INetworkSerializer, INetworkReliable, INetworkProperty, IDisposable, IList, IList<T>, IReadOnlyList<T>
{
	/// <summary>
	/// Represents a change in the list.
	/// </summary>
	private struct Change
	{
		public NotifyCollectionChangedAction Type { get; set; }
		public int Index { get; set; }
		public int MovedIndex { get; set; }
		public T Value { get; set; }
	}

	/// <summary>
	/// Get notified when the list has changed.
	/// </summary>
	public Action<NetListChangeEvent<T>> OnChanged;

	private readonly ObservableCollection<T> _list = new();
	private readonly List<Change> _changes = new();

	private int _readDepth;
	private bool _applyingNetworkChange;
	private bool _changedDuringRead;
	private bool _readInvalidated;
	private bool _needsReset;
	// A completed read's replacement must remain flushable during a later additive read.
	private bool _inheritedReset;
	// Compared with invocation-local checkpoints; later reads never inherit an old suppression flag.
	private ulong _replacementWriteSerial;
	// Later input must update a replacement already sent during this active read.
	private bool _replacementWrittenDuringRead;

	public NetList()
	{
		_list.CollectionChanged += OnCollectionChanged;
		AddResetChange();
	}

	/// <summary>
	/// Creates a networked list containing the supplied items, in order.
	/// </summary>
	public NetList( IEnumerable<T> collection ) : this()
	{
		ArgumentNullException.ThrowIfNull( collection );
		AddRange( collection );
	}

	public void Dispose()
	{
		_readInvalidated |= _readDepth > 0;
		_needsReset = false;
		_inheritedReset = false;
		_replacementWrittenDuringRead = false;
		_changes.Clear();
	}

	bool ICollection<T>.IsReadOnly => false;
	bool IList.IsReadOnly => false;
	bool IList.IsFixedSize => false;
	bool ICollection.IsSynchronized => false;
	object ICollection.SyncRoot => this;

	object IList.this[int index]
	{
		get => this[index];
		set => this[index] = (T)value;
	}

	/// <summary>
	/// <inheritdoc cref="IList.Add"/>
	/// </summary>
	int IList.Add( object value )
	{
		Add( (T)value );
		return Count - 1;
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.Remove"/>
	/// </summary>
	bool ICollection<T>.Remove( T item )
	{
		return Remove( item );
	}

	/// <summary>
	/// <inheritdoc cref="ICollection.CopyTo"/>
	/// </summary>
	void ICollection.CopyTo( Array array, int index )
	{
		(_list as ICollection).CopyTo( array, index );
	}

	/// <summary>
	/// <inheritdoc cref="IList.Contains"/>
	/// </summary>
	bool IList.Contains( object value )
	{
		return _list.Contains( (T)value );
	}

	/// <summary>
	/// <inheritdoc cref="IList.IndexOf( object )"/>
	/// </summary>
	int IList.IndexOf( object value )
	{
		return _list.IndexOf( (T)value );
	}

	/// <summary>
	/// <inheritdoc cref="IList.Insert"/>
	/// </summary>
	void IList.Insert( int index, object value )
	{
		Insert( index, (T)value );
	}

	/// <summary>
	/// <inheritdoc cref="IList.Remove"/>
	/// </summary>
	void IList.Remove( object value )
	{
		Remove( (T)value );
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.Clear"/>
	/// </summary>
	public void Clear()
	{
		if ( !CanWriteChanges() )
			return;

		_list.Clear();
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.Contains"/>
	/// </summary>
	public bool Contains( T item )
	{
		return _list.Contains( item );
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.CopyTo( T[], int )"/>
	/// </summary>
	public void CopyTo( T[] array, int arrayIndex )
	{
		_list.CopyTo( array, arrayIndex );
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.Add"/>
	/// </summary>
	public void Add( T value )
	{
		if ( !CanWriteChanges() )
			return;

		_list.Add( value );
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.AddRange"/>
	/// </summary>
	public void AddRange( IEnumerable<T> collection )
	{
		if ( !CanWriteChanges() )
			return;

		foreach ( var value in collection )
		{
			_list.Add( value );
		}
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.Remove"/>
	/// </summary>
	public bool Remove( T value )
	{
		return CanWriteChanges() && _list.Remove( value );
	}

	/// <summary>
	/// Performs an action on each item, in order. The action must not modify the list.
	/// </summary>
	public void ForEach( Action<T> action )
	{
		ArgumentNullException.ThrowIfNull( action );
		foreach ( var item in _list )
			action( item );
	}

	/// <summary>
	/// Removes matching items and returns the number removed. Evaluates the predicate in list order.
	/// </summary>
	public int RemoveAll( Predicate<T> match )
	{
		ArgumentNullException.ThrowIfNull( match );
		if ( !CanWriteChanges() )
			return 0;

		// Evaluate before removing so predicates can inspect the original list. Remove backwards
		// to keep the indices valid, recording every removal for network replication.
		List<int> indices = null;
		for ( var i = 0; i < _list.Count; i++ )
		{
			if ( match( _list[i] ) )
				(indices ??= []).Add( i );
		}

		if ( indices is null )
			return 0;

		for ( var i = indices.Count - 1; i >= 0; i-- )
			RemoveAt( indices[i] );

		return indices.Count;
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.IndexOf( T )"/>
	/// </summary>
	public int IndexOf( T item )
	{
		return _list.IndexOf( item );
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.Insert"/>
	/// </summary>
	public void Insert( int index, T value )
	{
		if ( !CanWriteChanges() )
			return;

		_list.Insert( index, value );
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.RemoveAt"/>
	/// </summary>
	public void RemoveAt( int index )
	{
		if ( !CanWriteChanges() )
			return;

		_list.RemoveAt( index );
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.Count"/>
	/// </summary>
	public int Count => _list.Count;

	public T this[int key]
	{
		get
		{
			return _list[key];
		}
		set
		{
			if ( !CanWriteChanges() )
				return;

			_list[key] = value;
		}
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.GetEnumerator"/>
	/// </summary>
	public IEnumerator<T> GetEnumerator()
	{
		return _list.GetEnumerator();
	}

	/// <summary>
	/// <inheritdoc cref="List{T}.GetEnumerator"/>
	/// </summary>
	IEnumerator IEnumerable.GetEnumerator()
	{
		return ((IEnumerable)_list).GetEnumerator();
	}

	private INetworkProxy Parent { get; set; }

	void INetworkProperty.Init( int slot, INetworkProxy parent )
	{
		if ( _readDepth > 0 && !ReferenceEquals( Parent, parent ) )
		{
			_readInvalidated = true;
			_needsReset = false;
			_inheritedReset = false;
			_replacementWrittenDuringRead = false;
			_changes.Clear();
		}
		Parent = parent;
	}

	/// <summary>
	/// Do we have any pending changes?
	/// </summary>
	bool INetworkSerializer.HasChanges => _inheritedReset || _needsReset || _changes.Count > 0;

	/// <summary>
	/// Write any changed items to a <see cref="ByteStream"/>.
	/// </summary>
	void INetworkSerializer.WriteChanged( ref ByteStream data )
	{
		// A previous read's replacement is already owed, even if a later callback transfers
		// control. Otherwise keep this read's own deltas until its incoming value finishes.
		if ( _inheritedReset || (_needsReset && _readDepth == 0) )
		{
			_changes.Clear();
			AddResetChange();
		}
		_needsReset = false;
		_inheritedReset = false;

		try
		{
			// We are sending changes, not a full update. This flag indicates that.
			data.Write( false );
			data.Write( _changes.Count );
			var wroteReset = false;

			foreach ( var change in _changes )
			{
				data.Write( change.Type );
				wroteReset |= change.Type == NotifyCollectionChangedAction.Reset;
				data.Write( change.Index );
				data.Write( change.MovedIndex );
				WriteValue( change.Value, ref data );
			}

			// A complete outgoing replacement supersedes older input once this peer loses control.
			if ( _readDepth > 0 && wroteReset )
			{
				_replacementWriteSerial = unchecked(_replacementWriteSerial + 1);
				_replacementWrittenDuringRead = true;
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Error when writing NetList changes - {e.Message}" );
		}

		_changes.Clear();
	}

	/// <summary>
	/// Read a network update from a <see cref="ByteStream"/>.
	/// </summary>
	void INetworkSerializer.Read( ref ByteStream data )
	{
		var replacementWriteSerial = _replacementWriteSerial;
		if ( _readDepth++ == 0 )
		{
			_changes.Clear();
			// Additive updates do not supersede a completed read's pending replacement.
			// An incoming full value or Reset clears it in ResetFromNetwork instead.
			_changedDuringRead = _inheritedReset = _needsReset && CanWriteChanges();
			_needsReset = false;
			_readInvalidated = false;
			_replacementWrittenDuringRead = false;
		}

		var wasApplying = _applyingNetworkChange;
		_applyingNetworkChange = true;
		try
		{
			var isFullUpdate = data.Read<bool>();

			if ( isFullUpdate )
				ReadAll( ref data, replacementWriteSerial );
			else
				ReadChanged( ref data, replacementWriteSerial );
		}
		catch ( Exception e )
		{
			_readInvalidated = true;
			_inheritedReset = false;
			_replacementWrittenDuringRead = false;
			Log.Warning( e, $"Error when reading NetList - {e.Message}" );
		}
		finally
		{
			_applyingNetworkChange = wasApplying;
			if ( --_readDepth == 0 )
			{
				_changes.Clear();
				_inheritedReset = false;
				_replacementWrittenDuringRead = false;
				_needsReset = !_readInvalidated && _changedDuringRead && CanWriteChanges();
				if ( _needsReset && Parent is INetworkWakeable networkWakeable )
					networkWakeable.MarkDirty();
			}
		}
	}

	/// <summary>
	/// Write all items to a <see cref="ByteStream"/>.
	/// </summary>
	void INetworkSerializer.WriteAll( ref ByteStream data )
	{
		try
		{
			// We are sending a full update. This flag indicates that.
			data.Write( true );
			data.Write( _list.Count );

			foreach ( var item in _list )
			{
				WriteValue( item, ref data );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Error when writing NetList - {e.Message}" );
		}
	}

	/// <summary>
	/// Read all changes in the list as if we're building it for the first time.
	/// </summary>
	private void ReadAll( ref ByteStream data, ulong replacementWriteSerial )
	{
		ResetFromNetwork();

		var count = data.Read<int>();

		for ( var i = 0; i < count; i++ )
		{
			var value = ReadValue( ref data );
			if ( ShouldDiscardReadTail( replacementWriteSerial ) ) continue;
			_list.Add( value );
		}
	}

	/// <summary>
	/// Read any changed items from a <see cref="ByteStream"/>.
	/// </summary>
	private void ReadChanged( ref ByteStream data, ulong replacementWriteSerial )
	{
		var count = data.Read<int>();

		for ( var i = 0; i < count; i++ )
		{
			var type = data.Read<NotifyCollectionChangedAction>();
			var index = data.Read<int>();
			var movedIndex = data.Read<int>();
			var value = ReadValue( ref data );
			if ( ShouldDiscardReadTail( replacementWriteSerial ) ) continue;

			if ( type == NotifyCollectionChangedAction.Add )
			{
				if ( index >= 0 && index <= _list.Count )
					_list.Insert( index, value );
				else
					_list.Add( value );
			}
			else if ( type == NotifyCollectionChangedAction.Remove )
			{
				if ( index >= 0 && index < _list.Count )
				{
					var element = _list.ElementAt( index );
					_list.RemoveAt( index );
				}
			}
			else if ( type == NotifyCollectionChangedAction.Reset )
			{
				ResetFromNetwork();
			}
			else if ( type == NotifyCollectionChangedAction.Replace )
			{
				if ( index >= 0 && index < _list.Count )
					_list[index] = value;
			}
			else if ( type == NotifyCollectionChangedAction.Move )
			{
				if ( index >= 0 && index < _list.Count && movedIndex >= 0 && movedIndex < _list.Count )
					_list.Move( index, movedIndex );
			}
		}
	}

	// Values must be decoded before this check so following reliable fields remain aligned.
	private bool ShouldDiscardReadTail( ulong replacementWriteSerial ) =>
		_replacementWriteSerial != replacementWriteSerial && !CanWriteChanges();

	private void ResetFromNetwork()
	{
		// This incoming replacement supersedes earlier callback edits. A callback
		// invoked by Clear can establish a new obligation for the replacement.
		_changes.Clear();
		_needsReset = false;
		_inheritedReset = false;
		_replacementWrittenDuringRead = false;
		_changedDuringRead = false;
		_list.Clear();
	}

	private void OnCollectionChanged( object sender, NotifyCollectionChangedEventArgs e )
	{
		var changeEvent = new NetListChangeEvent<T>
		{
			Type = e.Action,
			Index = e.Action == NotifyCollectionChangedAction.Add ? e.NewStartingIndex : e.OldStartingIndex,
			MovedIndex = e.NewStartingIndex,
			OldValue = (e.OldItems is not null && e.OldItems.Count > 0) ? (T)e.OldItems[0] : default,
			NewValue = (e.NewItems is not null && e.NewItems.Count > 0) ? (T)e.NewItems[0] : default
		};

		// Record this mutation before callbacks can enqueue another one.
		RecordChange( e );
		var wasApplying = _applyingNetworkChange;
		_applyingNetworkChange = false;
		try
		{
			OnChanged?.InvokeWithWarning( changeEvent );
		}
		finally
		{
			_applyingNetworkChange = wasApplying;
		}
	}

	private void RecordChange( NotifyCollectionChangedEventArgs e )
	{
		if ( _readDepth > 0 && _readInvalidated )
			return;

		if ( _applyingNetworkChange )
		{
			// A callback can flush a replacement without giving up ownership. Keep later
			// applied input flushable before another callback transfers control.
			if ( _replacementWrittenDuringRead && CanWriteChanges() )
				_changedDuringRead = _inheritedReset = true;
			return;
		}

		if ( !CanWriteChanges() )
			return;

		if ( _readDepth > 0 )
		{
			_changedDuringRead = true;
			_needsReset = true;
		}

		if ( Parent is INetworkWakeable networkWakeable )
			networkWakeable.MarkDirty();

		// Indexed deltas are relative to an intermediate incoming state. A single
		// replacement, materialized when written, describes the eventual contents.
		if ( _needsReset && _readDepth == 0 )
			return;

		if ( e.Action == NotifyCollectionChangedAction.Add )
		{
			var change = new Change { Index = e.NewStartingIndex, Value = (T)e.NewItems[0], Type = e.Action };
			_changes.Add( change );
		}
		else if ( e.Action == NotifyCollectionChangedAction.Remove )
		{
			var change = new Change { Index = e.OldStartingIndex, Type = e.Action };
			_changes.Add( change );
		}
		else if ( e.Action == NotifyCollectionChangedAction.Reset )
		{
			AddResetChange();
		}
		else if ( e.Action == NotifyCollectionChangedAction.Replace )
		{
			var change = new Change { Index = e.OldStartingIndex, Type = e.Action, Value = (T)e.NewItems[0] };
			_changes.Add( change );
		}
		else if ( e.Action == NotifyCollectionChangedAction.Move )
		{
			var change = new Change { Index = e.OldStartingIndex, MovedIndex = e.NewStartingIndex, Type = e.Action };
			_changes.Add( change );
		}
	}

	private static T ReadValue( ref ByteStream data )
	{
		var value = GlobalContext.Current.TypeLibrary.FromBytes<object>( ref data );
		return (T)value;
	}

	private static void WriteValue( T value, ref ByteStream data )
	{
		GlobalContext.Current.TypeLibrary.ToBytes( value, ref data );
	}

	private bool CanWriteChanges() => !Parent?.IsProxy ?? true;

	private void AddResetChange()
	{
		var change = new Change { Type = NotifyCollectionChangedAction.Reset };
		_changes.Add( change );

		for ( var i = 0; i < _list.Count; i++ )
		{
			var item = _list[i];
			change = new Change { Index = -1, Value = item, Type = NotifyCollectionChangedAction.Add };
			_changes.Add( change );
		}
	}
}
