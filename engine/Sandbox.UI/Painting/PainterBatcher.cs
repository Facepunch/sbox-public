using Sandbox.UI;
using Sandbox.Rendering;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

internal partial class PainterBatcher
{
	static readonly ConditionalWeakTable<IBufferDevice, GpuBuffer<int>> QuadIndexBuffers = new();
	// All tables are cumulative within a frame and only need one buffer per frame slot.
	const int FrameCount = 3;
	int _frameIndex;
	readonly GpuTable<GPUBoxInstance> _textTable = new( "PainterTextInstances" );
	readonly GpuTable<UICssBoxBatched.BoxInstance> _boxTable = new( "BoxInstances" );
	readonly GpuTable<(Painter.Scissoring Scissor, int Next), UICssBoxBatched.ScissorInstance> _scissorTable = new( "ScissorBuffer", keepKeys: true );
	readonly GpuTable<Matrix, UICssBoxBatched.TransformInstance> _transformTable = new( "TransformBuffer" );
	readonly GpuTable<GradientInfo, UICssBoxBatched.GradientInstance> _gradientTable = new( "GradientBuffer", keepKeys: true );
	readonly GpuTable<UICssBoxBatched.BorderShape, UICssBoxBatched.BorderShape> _shapeTable = new( "BorderShapeBuffer" );
	readonly GpuTable<UICssBoxBatched.PathPrimitive> _pathTable = new( "PathBuffer" );
	readonly GpuTable<UICssBoxBatched.PathNode> _pathNodeTable = new( "PathNodeBuffer" );
	readonly IGpuTable[] _tables;
	readonly Dictionary<Painter.Path.Data, int> _pathLookup = new( ReferenceEqualityComparer.Instance );
	readonly Dictionary<(int Clip, Matrix Transform, int Inherited), int> _drawClipLookup = [];
	readonly List<int> _drawClipStack = [];

	internal IReadOnlyList<UICssBoxBatched.BoxInstance> Instances => _boxTable.Items;
	internal IReadOnlyList<UICssBoxBatched.ScissorInstance> Scissors => _scissorTable.Items;
	internal IReadOnlyList<UICssBoxBatched.TransformInstance> Transforms => _transformTable.Items;
	internal IReadOnlyList<UICssBoxBatched.GradientInstance> Gradients => _gradientTable.Items;
	internal IReadOnlyList<UICssBoxBatched.BorderShape> Shapes => _shapeTable.Items;
	internal IReadOnlyList<UICssBoxBatched.PathPrimitive> Paths => _pathTable.Items;
	internal IReadOnlyList<UICssBoxBatched.PathNode> PathNodes => _pathNodeTable.Items;
	internal IReadOnlyList<GPUBoxInstance> TextRows => _textTable.Items;

	internal void Add( in UICssBoxBatched.BoxInstance instance )
	{
		_boxTable.Add( instance );
		_boxMeta.Add( (byte)_blendMode );
	}

	internal void Rewind( int count )
	{
		_boxTable.Rewind( count );
		_boxMeta.RemoveRange( count, _boxMeta.Count - count );
	}

	internal void Tint( int first, int count, Color color )
	{
		foreach ( ref var instance in _boxTable.AsSpan().Slice( first, count ) )
		{
			instance.Color = color;
			instance.TextureIndex = 0;
		}
	}

	internal void Dispose()
	{
		foreach ( var table in _tables ) table.Dispose();
	}

	internal int GpuBufferCount => _tables.Sum( table => table.BufferCount );

	// Layer caching: instances are hashed while a target is pushed, so a layer's content hash is the difference between
	// two readings. Volatile counts draws the hash can't see - native commands, backdrops, live textures
	readonly HashState _hash = new();
	internal int Volatile;
	internal int ContentSum { get { var sum = 0; foreach ( var table in _tables ) sum += table.Sum; return sum + _hash.Extra; } }

	internal void AdvanceFrame()
	{
		_previousGeneration = _generation;
		_generation = NextGeneration();
		(_previousBoxMeta, _boxMeta) = (_boxMeta, _previousBoxMeta);
		_boxMeta.Clear();
		_hash.Layers = 0;
		_frameIndex = (_frameIndex + 1) % FrameCount;
		foreach ( var table in _tables ) table.Clear();
		_pathLookup.Clear();
		_drawClipLookup.Clear();
	}

	internal int GetOrAddScissor( in Painter.Scissoring scissor, int next = -1 )
	{
		if ( scissor.IsEmpty )
			return next;

		return _scissorTable.TryGet( (scissor, next), out var index ) ? index
			: _scissorTable.Add( (scissor, next), UICssBoxBatched.ScissorInstance.From( scissor, next ) );
	}

	internal int GetOrAddDrawClip( int index, Matrix parentTransform, int inherited )
	{
		_drawClipStack.Clear();
		int next = inherited;
		while ( index >= 0 )
		{
			if ( _drawClipLookup.TryGetValue( (index, parentTransform, inherited), out next ) )
			{
				_scissorTable.Fold( _scissorTable.AsSpan().Slice( next, 1 ) );
				break;
			}
			_drawClipStack.Add( index );
			index = DrawClips[index].Parent;
			next = inherited;
		}
		if ( _drawClipStack.Count == 0 ) return next;
		var inverse = parentTransform.Inverted;
		for ( int i = _drawClipStack.Count - 1; i >= 0; i-- )
		{
			index = _drawClipStack[i];
			var clip = DrawClips[index];
			next = GetOrAddScissor( Painter.Scissoring.Single( clip.Rect, clip.Radii, inverse * clip.Matrix ), next );
			_drawClipLookup.Add( (index, parentTransform, inherited), next );
		}
		return next;
	}

	internal int GetOrAddGradient( in GradientInfo gradient )
	{
		return _gradientTable.TryGet( gradient, out var index ) ? index
			: _gradientTable.Add( gradient, UICssBoxBatched.GradientInstance.From( in gradient ) );
	}

	internal int GetOrAddShape( in UICssBoxBatched.BorderShape shape )
	{
		if ( shape.Kind == UICssBoxBatched.ShapeKind.None )
			return -1;

		return _shapeTable.GetOrAdd( shape, shape );
	}

	/// <summary>
	/// Adds a shape without looking for an equal one. Painter draws rarely repeat a shape, so the lookup costs more than the entry.
	/// </summary>
	internal int AddShape( in UICssBoxBatched.BorderShape shape ) => _shapeTable.Add( shape );

	internal int GetOrAddPath( Painter.Path.Data path )
	{
		if ( _pathLookup.TryGetValue( path, out var existing ) )
			return existing;

		// Stroke paths reuse PolygonCount as a one-based reference to their alignment mask.
		var maskIndex = path.AlignmentMask is { } mask ? GetOrAddPath( mask ) + 1 : 0;
		// Validate both cumulative tables before changing either one.
		GetBufferCapacity<UICssBoxBatched.PathPrimitive>( (long)_pathTable.Count + path.Primitives.Length );
		GetBufferCapacity<UICssBoxBatched.PathNode>( (long)_pathNodeTable.Count + path.Nodes.Length );
		var shape = path.Shape;
		if ( maskIndex != 0 ) shape.PolygonCount = maskIndex;
		shape.PathOffset = _pathTable.Count;
		shape.PathCount = path.Primitives.Length;
		_pathTable.AddRange( path.Primitives );
		shape.PathNodeOffset = _pathNodeTable.Count;
		shape.PathNodeCount = path.Nodes.Length;
		_pathNodeTable.AddRange( path.Nodes );
		var index = _shapeTable.Add( shape );
		_pathLookup.Add( path, index );
		return index;
	}

	/// <summary>
	/// Submits transient geometry using a retained alignment mask.
	/// </summary>
	internal int AddPath( UICssBoxBatched.BorderShape shape, ReadOnlySpan<UICssBoxBatched.PathPrimitive> primitives, Painter.Path.Data alignmentMask )
	{
		ArgumentOutOfRangeException.ThrowIfGreaterThan( primitives.Length, Painter.Path.Data.MaxPrimitiveCount );
		return AddPath( shape, primitives, alignmentMask is null ? 0 : GetOrAddPath( alignmentMask ) + 1 );
	}

	/// <summary>
	/// Copies transient geometry directly into the batch and builds its hierarchy in place.
	/// The returned shape index remains valid until the batcher's tables are cleared.
	/// Mask indices are one-based references to an already appended shape, or zero for no mask.
	/// </summary>
	internal int AddPath( UICssBoxBatched.BorderShape shape, ReadOnlySpan<UICssBoxBatched.PathPrimitive> primitives, int maskIndex = 0 )
	{
		ArgumentOutOfRangeException.ThrowIfGreaterThan( primitives.Length, Painter.Path.Data.MaxPrimitiveCount );
		int nodeCount = checked(Math.Max( 0, primitives.Length * 2 - 1 ));
		GetBufferCapacity<UICssBoxBatched.PathPrimitive>( (long)_pathTable.Count + primitives.Length );
		GetBufferCapacity<UICssBoxBatched.PathNode>( (long)_pathNodeTable.Count + nodeCount );
		if ( maskIndex != 0 ) shape.PolygonCount = maskIndex;
		shape.PathOffset = _pathTable.Count;
		shape.PathCount = primitives.Length;
		shape.PathNodeOffset = _pathNodeTable.Count;
		shape.PathNodeCount = nodeCount;
		_pathTable.AddRange( primitives );
		Painter.Path.Data.BuildNodes( shape, primitives, _pathNodeTable.Append( nodeCount ) );
		return _shapeTable.Add( shape );
	}

	internal int GetOrAddTransform( Matrix mat )
	{
		return _transformTable.TryGet( mat, out var index ) ? index
			: _transformTable.Add( mat, new UICssBoxBatched.TransformInstance { Mat = mat } );
	}

	void Draw( int offset, int count )
	{
		if ( !UIHost.GraphicsAvailable() ) return;

		var quadIndexBuffer = EnsureQuadIndexBuffer();

		if ( Material.UI.BatchedBox?.IsValid() != true )
			return;

		ref readonly var target = ref Destination;
		var attributes = _commands.BeginDrawAttributes();
		attributes.Set( "LayerMat", target.LayerMatrix );
		if ( target.GammaOutput.HasValue ) attributes.Set( "UIGammaOutput", target.GammaOutput.Value );
		attributes.SetCombo( "D_POLYGON_POINTS", _polygonPointTable.Count > 0 ? 1 : 0 );
		foreach ( var table in _tables ) table.Bind( _frameIndex, attributes );
		GpuFontGlyphCache.Bind( attributes );
		attributes.Set( "InstanceOffset", offset );
		attributes.SetCombo( "D_BLENDMODE", (int)_blendMode );
		attributes.SetCombo( "D_WORLDPANEL", target.WorldPanelCombo );

		// Screen-space boxes sit at the near plane, in front of whatever depth is bound: a test that always passes, but one that
		// made a HUD painted over a multisampled frame resolve its depth for it every frame
		attributes.SetCombo( "D_NO_ZTEST", target.WorldPanelCombo == 0 ? 1 : 0 );
		attributes.SetCombo( "D_PAINTER_SCREENPIXELS", target.MapScreenPixels );
		_commands.DrawIndexedInstanced( (GpuBuffer)quadIndexBuffer, Material.UI.BatchedBox, count, attributes );
	}

	internal void BindScissor( PaintAttributes attributes, int index )
	{
		if ( UIHost.GraphicsAvailable() )
			_scissorTable.Bind( _frameIndex, attributes );
		attributes.Set( "PainterScissorIndex", index );
	}

	/// <summary>
	/// Writes everything recorded draws read into the GPU tables. Called when painting ends, before the commands can run.
	/// </summary>
	internal void UploadTables()
	{
		foreach ( var table in _tables ) table.Upload();
	}

	internal sealed class HashState { internal int Layers, Ordinal, Extra; }

	internal interface IGpuTable
	{
		int BufferCount { get; }
		int Sum { get; }
		HashState Hash { set; }
		void Clear();
		void Bind( int frame, PaintAttributes attributes );
		void Upload();
		void Dispose();
	}

	/// <summary>
	/// A table of shader instances that grows through a frame and is mirrored into a GPU buffer for the draws that read it.
	/// Draws only bind the buffer; the entries are written once painting ends, in as few uploads as possible.
	/// </summary>
	internal class GpuTable<T>( string attribute ) : IGpuTable where T : unmanaged
	{
		List<T> _items = [];

		// Last frame's entries, which recordings of unchanged panels are replayed from (PainterBatcher.Replay)
		List<T> _previous = [];
		readonly GpuBuffer<T>[] _buffers = new GpuBuffer<T>[FrameCount];
		int _uploaded;

		// The buffer recorded draws read, which entries since _uploaded still have to be written to
		GpuBuffer<T> _bound;

		// The current frame's rows whichever list holds them, so a reference kept across a new frame sees the new rows
		ItemsView _view;
		internal IReadOnlyList<T> Items => _view ??= new ItemsView( this );
		internal int Count => _items.Count;
		internal T this[int index] => _items[index];

		sealed class ItemsView( GpuTable<T> table ) : IReadOnlyList<T>
		{
			public T this[int index] => table._items[index];
			public int Count => table._items.Count;
			public IEnumerator<T> GetEnumerator() => table._items.GetEnumerator();
			System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
		}
		internal Span<T> AsSpan() => CollectionsMarshal.AsSpan( _items );
		internal ReadOnlySpan<T> Previous => CollectionsMarshal.AsSpan( _previous );
		public int BufferCount => _buffers.Count( b => b != null );
		public int Sum { get; private set; }
		public HashState Hash { get; set; }

		internal int Add( in T item )
		{
			Append( 1 )[0] = item;
			Fold( new ReadOnlySpan<T>( in item ) );
			return _items.Count - 1;
		}

		internal void AddRange( ReadOnlySpan<T> items )
		{
			_items.AddRange( items );
			Fold( items );
		}

		internal void Fold( ReadOnlySpan<T> items )
		{
			var state = Hash;
			if ( state.Layers == 0 ) return;
			var hash = new HashCode();
			hash.AddBytes( MemoryMarshal.AsBytes( items ) );
			Sum += HashCode.Combine( hash.ToHashCode(), state.Ordinal++ );
		}

		// The caller must fill every element before another table mutation or upload.
		internal Span<T> Append( int count )
		{
			int start = _items.Count;
			CollectionsMarshal.SetCount( _items, checked(start + count) );
			return CollectionsMarshal.AsSpan( _items ).Slice( start, count );
		}

		internal void Rewind( int count )
		{
			_items.RemoveRange( count, _items.Count - count );
			_uploaded = Math.Min( _uploaded, count );
		}

		/// <summary>
		/// Starts the next frame's entries, keeping this frame's as <see cref="Previous"/>.
		/// </summary>
		public virtual void Clear()
		{
			(_previous, _items) = (_items, _previous);
			_items.Clear();
			_uploaded = 0;
			_bound = null;
		}

		public void Bind( int frame, PaintAttributes attributes )
		{
			if ( _items.Count == 0 ) return;

			ref var buffer = ref _buffers[frame];
			if ( buffer is null || buffer.ElementCount < _items.Count )
			{
				// Draws already recorded read the old buffer, so it gets what fits before being replaced.
				// Don't Dispose it here — may be called off the main thread. It's cleaned up by the GC finalizer.
				Upload();
				// The UI draws these on the device it records on; Source 2's copy (kept by the editor) is never read
				buffer = new GpuBuffer<T>( GetBufferCapacity<T>( _items.Count ) );
				_uploaded = 0;
			}

			_bound = buffer;
			attributes.Set( attribute, (GpuBuffer)buffer );
		}

		public void Upload()
		{
			if ( _bound is null ) return;

			int end = Math.Min( _items.Count, _bound.ElementCount );
			if ( end > _uploaded )
			{
				_bound.SetData<T>( CollectionsMarshal.AsSpan( _items )[_uploaded..end], _uploaded );
				_uploaded = end;
			}
		}

		public void Dispose()
		{
			for ( int i = 0; i < _buffers.Length; i++ )
			{
				_buffers[i]?.Dispose();
				_buffers[i] = null; // painting again makes new ones
			}
			_bound = null;
		}
	}

	/// <summary>
	/// A GpuTable that also remembers which key produced each entry, so equal keys share one entry.
	/// </summary>
	internal sealed class GpuTable<TKey, T>( string attribute, bool keepKeys = false ) : GpuTable<T>( attribute ) where T : unmanaged
	{
		readonly Dictionary<TKey, int> _lookup = [];

		// The key of each entry, this frame's and last frame's, for entries that can't be made again from their value alone
		List<TKey> _keys = keepKeys ? [] : null;
		List<TKey> _previousKeys = keepKeys ? [] : null;

		/// <summary>The key last frame's entry at <paramref name="index"/> was added with. Only for tables that keep keys.</summary>
		internal ref readonly TKey PreviousKey( int index ) => ref CollectionsMarshal.AsSpan( _previousKeys )[index];

		internal bool TryGet( in TKey key, out int index )
		{
			if ( !_lookup.TryGetValue( key, out index ) ) return false;
			Fold( AsSpan().Slice( index, 1 ) ); // A reused entry is content too: same index, maybe a different value than last frame
			return true;
		}

		/// <summary>
		/// Resolves an already constructed value with one dictionary probe, including on insertion.
		/// </summary>
		internal int GetOrAdd( in TKey key, in T item )
		{
			ref int index = ref CollectionsMarshal.GetValueRefOrAddDefault( _lookup, key, out bool exists );
			if ( !exists )
			{
				index = Add( item );
				_keys?.Add( key );
			}
			return index;
		}

		internal int Add( in TKey key, in T item )
		{
			var index = Add( item );
			_lookup.Add( key, index );
			_keys?.Add( key );
			return index;
		}

		public override void Clear()
		{
			base.Clear();
			_lookup.Clear();
			if ( _keys is null ) return;
			(_previousKeys, _keys) = (_keys, _previousKeys);
			_keys.Clear();
		}
	}

	// GpuBuffer uses 32-bit byte offsets. Growth must respect that limit as well as managed indexing.
	internal static int MaxBufferElements<T>() where T : unmanaged => (int)Math.Min( Array.MaxLength, uint.MaxValue / (long)Unsafe.SizeOf<T>() );

	internal static int GetBufferCapacity<T>( long required ) where T : unmanaged
	{
		int maximum = MaxBufferElements<T>();
		if ( required < 0 || required > maximum )
			throw new InvalidOperationException( $"The UI {typeof( T ).Name} table exceeds the GPU buffer's 32-bit byte capacity." );
		return (int)Math.Min( maximum, Math.Max( 64u, BitOperations.RoundUpToPowerOf2( (uint)required ) ) );
	}

	static GpuBuffer<int> EnsureQuadIndexBuffer() => QuadIndexBuffers.GetValue( BufferServices.Current, _ =>
	{
		int[] indices = [0, 1, 2, 0, 2, 3];
		var buffer = new GpuBuffer<int>( 6, GpuBuffer.UsageFlags.Index );
		buffer.SetData( indices.AsSpan() );
		return buffer;
	} );
}
