using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Materials;
using Borealis.Shaders;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// A Borealis texture that's a <see cref="Borealis.Vulkan"/> texture. It remembers the layout its last recorded use left it
/// in, so Borealis's barriers, which name only where a texture is going, become full transitions.
/// </summary>
internal sealed class BackendTexture : GpuTexture
{
	readonly BackendDevice device;
	readonly TextureDesc desc;
	bool disposed;

	/// <summary>A depth clear invalidates any Hi-Z built from the previous contents.</summary>
	internal int DepthClears;

	/// <summary>
	/// The path the device loaded it for (<see cref="BackendDevice.LoadedMaterialTexture"/>'s holds), null for any other: a
	/// field rather than a table beside it, whose entries the collector walks at every collection.
	/// </summary>
	internal string LoadedPath;

	public BackendTexture( BackendDevice device, TextureHandle handle, in TextureDesc desc, string name )
	{
		this.device = device;
		this.desc = desc;
		Handle = handle;
		Name = name;
		Dimension = desc.Cube ? TextureDimension.TextureCube : desc.Depth > 1 ? TextureDimension.Texture3D : TextureDimension.Texture2D;
	}

	/// <summary>Its image's handle, which stays while the image is replaced for one of other mips as it streams (<see cref="Stream"/>, <see cref="Swap"/>).</summary>
	public TextureHandle Handle { get; }

	public string Name { get; }

	/// <summary>Its streaming state while only some of its mips may be resident, or null when it holds them all.</summary>
	public StreamedTexture Stream { get; set; }

	/// <summary>
	/// Replace the image between frames while preserving its handle and bindless index. An optional
	/// <paramref name="publish"/> predicate is checked when the swap is due.
	/// </summary>
	public void Swap( TextureHandle image, Func<bool> publish = null )
	{
		if ( disposed )
		{
			device.Gpu.Destroy( image );
			return;
		}

		Layout = ImageLayout.ShaderRead;
		FrameBufferMipShader = null;
		BackendContext.ForgetMipViews( this, device.Gpu );
		device.Gpu.ReplaceWhile( Handle, image, publish );
	}

	/// <summary>The layout the last recorded use left it in.</summary>
	public ImageLayout Layout { get; set; }

	/// <summary>For borrowed images, the lease owns the derived views and the image owner retains responsibility for destruction.</summary>
	internal ITextureLease Lease { get; init; }

	/// <summary>The tiled shader that last made a complete frame copy mip chain; null if it must be rebuilt.</summary>
	internal ShaderFile FrameBufferMipShader { get; set; }

	/// <summary>Its shape, which a shader binding it must expect.</summary>
	public TextureDimension Dimension { get; init; }

	public override int Width => desc.Width;
	public override int Height => desc.Height;
	public override int Mips => Math.Max( desc.Mips, 1 );
	public override TextureFormat Format => desc.Format;
	public override int Samples => Math.Max( desc.Samples, 1 );
	public override bool IsCube => desc.Cube;
	// What its image is, which a bindless read has to sample it as: a cube loaded from an array file is a cube array
	public override bool IsArray => Usable && device.Gpu.InfoOf( Handle ).Dimension is TextureDimension.TextureCubeArray or TextureDimension.Texture2DArray;
	public override bool IsValid => Usable;
	public override int BindlessIndex => Usable ? Math.Max( device.Gpu.BindlessIndex( Handle ), 0 ) : device.MissingTextureViewIndex( false );

	// Not disposed, and for a view, its lease not closed with its owner (the backend that made the image)
	bool Usable => !disposed && Lease is not { Closed: true };

	public override int ViewIndex( bool srgb, TextureViewDimension dimension )
	{
		// A plain 2D texture read as an array (a baked lightmap) needs a view of that shape: a descriptor of another shape in
		// its slot is an invalid read
		if ( dimension == TextureViewDimension.Texture2DArray && Usable && Dimension == TextureDimension.Texture2D && Samples == 1 && !IsArray ) return ArrayViewIndex();
		return BindlessIndex + (srgb ? 1 : 0);
	}

	// A one-layer 2D array view of its image, made the first time it's asked for and made again over a new image by the device
	// (Device.Replace, relocation), so its slot stays
	TextureViewHandle arrayView;
	readonly Lock arrayViewLock = new();

	int ArrayViewIndex()
	{
		lock ( arrayViewLock )
		{
			if ( !arrayView.IsValid )
			{
				arrayView = device.Gpu.CreateView( Handle, new TextureViewInfo { Dimension = TextureDimension.Texture2DArray, LayerCount = 1 }, bindless: true );
				Lease?.Adopt( arrayView );
			}

			return Math.Max( device.Gpu.BindlessIndex( arrayView ), 0 );
		}
	}

	public override void KeepResident() { }

	public override void Dispose()
	{
		if ( disposed ) return;
		disposed = true;
		Interlocked.Increment( ref device.TexturesDisposed );

		// A leased view's own views are the lease's, retired with it
		if ( Lease is { } lease )
		{
			BackendContext.DropMipViews( this );
			arrayView = default;
			lease.Dispose();
			return;
		}

		BackendContext.ForgetMipViews( this, device.Gpu );
		if ( arrayView.IsValid ) device.Gpu.Destroy( arrayView );
		device.Gpu.Destroy( Handle );
	}

	public override string ToString() => Name;
}

/// <summary>Tracks views created over a borrowed image so disposing or collecting the texture retires them together.</summary>
internal interface ITextureLease : IDisposable
{
	/// <summary>A view made over the image for the leased texture, destroyed when the lease ends.</summary>
	void Adopt( TextureViewHandle view );

	/// <summary>Whether the backend's texture lease queue has closed.</summary>
	bool Closed { get; }
}

/// <summary>
/// A <see cref="GpuBuffer"/>'s device side: a <see cref="Borealis.Vulkan"/> buffer in video memory. A borrowed one
/// (<paramref name="owned"/> false) is someone else's buffer, which disposing leaves alone.
/// </summary>
internal sealed class BackendBuffer( BackendDevice device, BufferHandle handle, long size, string name, bool owned = true ) : IDisposable
{
	public BufferHandle Handle { get; } = handle;
	public BackendDevice Device { get; } = device;
	public long Size { get; } = size;
	public string Name { get; } = name;
	bool disposed;

	/// <summary>
	/// Whether it can still be bound: not disposed, and for a borrowed one, its owner hasn't destroyed it (an engine buffer a
	/// game disposed while an object's attributes still name it). Draws bind the default buffer otherwise.
	/// </summary>
	public bool Live => !disposed && Device.Gpu.IsAlive( Handle );

	public void Dispose()
	{
		if ( disposed || !owned ) return;
		disposed = true;
		Device.Gpu.Destroy( Handle );
	}

	public override string ToString() => Name;
}

/// <summary>
/// Shader parameters fall back to their parent and store constant structs as bytes. <see cref="Version"/> tracks
/// changes through the parent chain.
/// </summary>
internal sealed class BackendParameters : ShaderParameters
{
	// Read without a lock by every recording thread (a frame's parameters are every segment's parent); written under gate
	readonly object gate = new();
	readonly AttributeMap values;
	readonly AttributeMap combos;
	static long mergeOrders;
	readonly long mergeOrder = Interlocked.Increment( ref mergeOrders );

	// Every parameter set's Version is a stamp from this one counter, so no two states, of one set or of two, share one
	static int stamps;

	static int NextStamp()
	{
		int stamp;
		do stamp = Interlocked.Increment( ref stamps ); while ( stamp == 0 );
		return stamp;
	}

	// Low bits hold this set's version. High bits hold the parent version observed with it.
	long state = (uint)NextStamp();

	/// <summary>Something here changed: a new stamp, keeping the parent's Version it's up to date with.</summary>
	void Changed()
	{
		long seen, next;
		do
		{
			seen = Volatile.Read( ref state );
			next = (seen & ~0xFFFFFFFFL) | (uint)NextStamp();
		}
		while ( Interlocked.CompareExchange( ref state, next, seen ) != seen );
	}

	public BackendParameters()
	{
		values = new AttributeMap( gate );
		combos = new AttributeMap( gate );
	}

	public BackendParameters Parent { get; set; }

	/// <summary>
	/// A shared counter assigns a fresh stamp when this set or its parent changes, so different states have distinct
	/// versions.
	/// </summary>
	public int Version
	{
		get
		{
			var parent = Parent?.Version ?? 0;
			while ( true )
			{
				var seen = Volatile.Read( ref state );
				if ( (int)(seen >> 32) == parent ) return (int)seen;
				var next = ((long)parent << 32) | (uint)NextStamp();
				if ( Interlocked.CompareExchange( ref state, next, seen ) == seen ) return (int)next;
			}
		}
	}

	public object Get( StringToken name )
	{
		for ( var p = this; p is not null; p = p.Parent )
		{
			if ( p.values.TryGet( name.Value, out var value ) ) return value;
		}

		return null;
	}

	public int? GetCombo( StringToken name )
	{
		for ( var p = this; p is not null; p = p.Parent )
		{
			if ( p.combos.TryGet( name.Value, out var value ) ) return (int)value;
		}

		return null;
	}

	void Store( StringToken name, object value )
	{
		lock ( gate )
		{
			if ( value is not byte[] && values.TryGet( name.Value, out var old ) && ReferenceEquals( old, value ) ) return;
			Replace( name.Value, value );
			Changed();
		}
	}

	// An unchanged value keeps the version stable and avoids boxing.
	void Store<T>( StringToken name, T value ) where T : struct
	{
		lock ( gate )
		{
			if ( values.TryGet( name.Value, out var old ) && old is T same && EqualityComparer<T>.Default.Equals( same, value ) ) return;

			// Shared boxes are immutable.
			if ( SharedBox( value ) is { } shared ) Replace( name.Value, shared );

			// Only the owning pass reads a pooled set, so it can overwrite its box.
			else if ( pooled && old is T && !IsShared( old ) ) System.Runtime.CompilerServices.Unsafe.Unbox<T>( old ) = value;

			// Other readers may still hold the current box. Write into a spare.
			else if ( TakeBox<T>( name.Value ) is { } spare )
			{
				System.Runtime.CompilerServices.Unsafe.Unbox<T>( spare ) = value;
				Replace( name.Value, spare );
			}
			else Replace( name.Value, value );

			Changed();
		}
	}

	static readonly object BoxedTrue = true, BoxedFalse = false;

	static bool IsShared( object box ) => box is int number ? number >= 0 && number < BoxedCombos.Length && ReferenceEquals( box, BoxedCombos[number] ) : box is bool flag && ReferenceEquals( box, flag ? BoxedTrue : BoxedFalse );

	static object SharedBox<T>( T value ) where T : struct
	{
		if ( typeof( T ) == typeof( int ) )
		{
			var number = System.Runtime.CompilerServices.Unsafe.As<T, int>( ref value );
			return number >= 0 && number < BoxedCombos.Length ? BoxedCombos[number] : null;
		}

		if ( typeof( T ) == typeof( bool ) ) return System.Runtime.CompilerServices.Unsafe.As<T, bool>( ref value ) ? BoxedTrue : BoxedFalse;
		return null;
	}

	void StoreMip( StringToken name, GpuTexture texture, int mip )
	{
		lock ( gate )
		{
			if ( values.TryGet( name.Value, out var old ) && old is TextureMip same && ReferenceEquals( same.Texture, texture ) && same.Mip == mip ) return;
			Replace( name.Value, MipOf( texture, mip ) );
			Changed();
		}
	}

	// Cache texture-mip records across frames.
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GpuTexture, TextureMip[]> textureMips = new();

	static TextureMip MipOf( GpuTexture texture, int mip )
	{
		if ( !textureMips.TryGetValue( texture, out var mips ) || mips.Length <= mip )
		{
			lock ( textureMips )
			{
				if ( !textureMips.TryGetValue( texture, out mips ) || mips.Length <= mip )
				{
					var grown = new TextureMip[Math.Max( mip + 1, texture.Mips )];
					mips?.CopyTo( grown, 0 );
					textureMips.AddOrUpdate( texture, grown );
					mips = grown;
				}
			}
		}

		return Volatile.Read( ref mips[mip] ) ?? Interlocked.CompareExchange( ref mips[mip], new TextureMip( texture, mip ), null ) ?? mips[mip];
	}

	// Keep two spare arrays per name under the gate. Reuse a spare for writes so concurrent readers can finish with the
	// current array.
	readonly Dictionary<uint, (byte[] First, byte[] Second)> spareBytes = new();

	byte[] TakeBytes( uint name, int size )
	{
		if ( !spareBytes.TryGetValue( name, out var spare ) ) return new byte[size];
		if ( spare.First?.Length == size )
		{
			if ( spare.Second is null ) spareBytes.Remove( name );
			else spareBytes[name] = (spare.Second, null);
			return spare.First;
		}

		if ( spare.Second?.Length == size )
		{
			spareBytes[name] = (spare.First, null);
			return spare.Second;
		}

		return new byte[size];
	}

	// Keep a name's replaced or cleared bytes to write next time, up to two
	void KeepBytes( uint name, byte[] bytes )
	{
		ref var spare = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( spareBytes, name, out _ );
		if ( ReferenceEquals( spare.First, bytes ) || ReferenceEquals( spare.Second, bytes ) ) return;
		spare = spare.First is null ? (bytes, spare.Second) : (bytes, spare.First);
	}

	// Set a value, keeping the bytes it replaces to write next time. Hold gate
	void Replace( uint name, object value )
	{
		if ( values.TryGet( name, out var old ) && !ReferenceEquals( old, value ) )
		{
			if ( old is byte[] previous ) KeepBytes( name, previous );
			else if ( old is ValueType && !IsShared( old ) ) KeepBox( name, old );
		}

		values.Set( name, value );
	}

	public override void Set( StringToken name, int value ) => Store( name, value );
	public override void Set( StringToken name, uint value ) => Store( name, value );
	public override void Set( StringToken name, float value ) => Store( name, value );
	public override void Set( StringToken name, bool value ) => Store( name, value );
	public override void Set( StringToken name, Vector2 value ) => Store( name, value );
	public override void Set( StringToken name, Vector3 value ) => Store( name, value );
	public override void Set( StringToken name, Vector4 value ) => Store( name, value );
	public override void Set( StringToken name, Vector2Int value ) => Store( name, value );
	public override void Set( StringToken name, Matrix value ) => Store( name, value );
	public override void Set( StringToken name, GpuTexture value, int mip = -1 )
	{
		if ( mip >= 0 && value is not null ) StoreMip( name, value, mip );
		else Store( name, value );
	}

	public override void Set( StringToken name, GpuBuffer value ) => Store( name, value );

	// Keep the ABI's marshalled size (which can differ from sizeof(T)) without asking the marshaller at every bind.
	static class ConstantSize<T> where T : unmanaged
	{
		public static readonly int Marshalled = Marshal.SizeOf<T>();
	}

	public override void SetData<T>( StringToken name, in T value )
	{
		var size = ConstantSize<T>.Marshalled;
		var length = Math.Min( System.Runtime.CompilerServices.Unsafe.SizeOf<T>(), size );
		var data = MemoryMarshal.AsBytes( new ReadOnlySpan<T>( in value ) );

		// The same bytes again change nothing. Looked at without the lock first (the map reads safely beside a writer):
		// recording threads set the same constants for each run of draws, and took the lock to find that out
		if ( values.TryGet( name.Value, out var known ) && Holds( known, data, length, size ) ) return;
		lock ( gate )
		{
			if ( values.TryGet( name.Value, out var old ) && Holds( old, data, length, size ) ) return;

			var bytes = TakeBytes( name.Value, size );
			bytes.AsSpan( length ).Clear();
			MemoryMarshal.Write( bytes, in value );
			Replace( name.Value, bytes );
			Changed();
		}
	}

	// Whether a value holds these bytes, zero-padded to size
	static bool Holds( object value, ReadOnlySpan<byte> data, int length, int size ) => value is byte[] current && current.Length == size
		&& current.AsSpan( 0, length ).SequenceEqual( data ) && !current.AsSpan( length ).ContainsAnyExcept( (byte)0 );

	public override void SetData( StringToken name, ReadOnlySpan<byte> data )
	{
		// The same bytes again change nothing; looked at without the lock first, as in SetData<T>
		if ( values.TryGet( name.Value, out var known ) && known is byte[] seen && seen.AsSpan().SequenceEqual( data ) ) return;
		lock ( gate )
		{
			if ( values.TryGet( name.Value, out var old ) && old is byte[] current && current.AsSpan().SequenceEqual( data ) ) return;

			var bytes = TakeBytes( name.Value, data.Length );
			data.CopyTo( bytes );
			Replace( name.Value, bytes );
			Changed();
		}
	}

	/// <summary>Combo values boxed once: combos are small numbers.</summary>
	static readonly object[] BoxedCombos = [.. Enumerable.Range( 0, 64 ).Select( v => (object)v )];

	public override void SetCombo( StringToken name, int value )
	{
		// The same value again changes nothing; looked at without the lock first, as in SetData<T>
		if ( combos.TryGet( name.Value, out var known ) && known is int seen && seen == value ) return;
		lock ( gate )
		{
			if ( combos.TryGet( name.Value, out var current ) && current is int same && same == value ) return;
			combos.Set( name.Value, value >= 0 && value < BoxedCombos.Length ? BoxedCombos[value] : value );
			Changed();
		}
	}

	public override bool GetBool( StringToken name, bool fallback = false ) => Get( name ) is bool value ? value : fallback;

	static readonly uint BakedLightingName = new StringToken( "BakedLightingConstantBuffer_t" ).Value;
	static readonly uint ProbeVolumeName = new StringToken( "PerBatchLightProbeVolumeConstantBuffer_t" ).Value;
	int lightingFreeVersion = -1;
	long lightingFreeKey;

	// Odd while the two above are written: read without the lock when even and the same before and after (every recording
	// thread asks for it per run of draws, and the lock kept them waiting on each other)
	int lightingFreeSequence;

	/// <summary>
	/// GPU-driven draws may share a bucket when only their per-draw lighting constants differ. Hash the remaining
	/// attributes and store their count in the high bits.
	/// </summary>
	internal long LightingFreeKey
	{
		get
		{
			var current = Version;
			var before = Volatile.Read( ref lightingFreeSequence );
			if ( (before & 1) == 0 )
			{
				var (version, key) = (Volatile.Read( ref lightingFreeVersion ), Volatile.Read( ref lightingFreeKey ));
				if ( version == current && Volatile.Read( ref lightingFreeSequence ) == before ) return key;
			}

			// The parent's first, so this lock is never held while taking another
			var parentKey = Parent?.LightingFreeKey;
			lock ( gate )
			{
				if ( lightingFreeVersion == current ) return lightingFreeKey;

				var hash = new HashCode();
				var count = 0;
				foreach ( var (name, value) in Sorted( values ) )
				{
					if ( name == ProbeVolumeName || name == BakedLightingName ) continue;
					hash.Add( name );
					if ( value is byte[] bytes ) hash.AddBytes( bytes );
					else hash.Add( value );
					count++;
				}

				foreach ( var (name, value) in Sorted( combos ) )
				{
					hash.Add( name ^ 0x9E3779B9u );
					hash.Add( (int)value );
					count++;
				}

				if ( parentKey is { } inherited ) hash.Add( inherited );
				var made = (long)count << 32 | (uint)hash.ToHashCode();
				Interlocked.Increment( ref lightingFreeSequence );
				lightingFreeKey = made;
				lightingFreeVersion = current;
				Interlocked.Increment( ref lightingFreeSequence );
				return made;
			}
		}
	}

	/// <summary>Sort by key so insertion order cannot affect the hash. Caller holds the gate.</summary>
	static List<(uint Key, object Value)> Sorted( AttributeMap map )
	{
		var entries = new List<(uint, object)>( map.Count );
		for ( int i = 0; i < map.Slots; i++ )
		{
			if ( map.At( i, out var key, out var value ) ) entries.Add( (key, value) );
		}

		entries.Sort( static ( a, b ) => a.Item1.CompareTo( b.Item1 ) );
		return entries;
	}

	/// <summary>What material objects keep of these as an object's attributes (<see cref="ObjectLayer"/>), made when first set.</summary>
	internal ObjectLayer Layer;

	/// <summary>The names of the values set here and above, and the combos with their values (the nearest wins).</summary>
	internal void Names( HashSet<uint> values, Dictionary<uint, int> combosSet )
	{
		lock ( gate )
		{
			for ( int i = 0; i < this.values.Slots; i++ )
			{
				if ( this.values.At( i, out var key, out _ ) ) values.Add( key );
			}

			for ( int i = 0; i < combos.Slots; i++ )
			{
				if ( combos.At( i, out var key, out var value ) ) combosSet.TryAdd( key, (int)value );
			}
		}

		Parent?.Names( values, combosSet );
	}

	/// <summary>The textures set here (not a parent's), into <paramref name="into"/>.</summary>
	internal void TexturesInto( List<BackendTexture> into )
	{
		lock ( gate )
		{
			for ( int i = 0; i < values.Slots; i++ )
			{
				if ( values.At( i, out _, out var value ) && value is BackendTexture texture ) into.Add( texture );
			}
		}
	}

	public override void MergeTo( ShaderParameters target )
	{
		var into = (BackendParameters)target;
		if ( ReferenceEquals( into, this ) ) return;

		var first = mergeOrder < into.mergeOrder ? this : into;
		var second = first == this ? into : this;
		lock ( first.gate )
		{
			lock ( second.gate )
			{
				for ( int i = 0; i < values.Slots; i++ )
				{
					if ( !values.At( i, out var key, out var value ) ) continue;
					switch ( value )
					{
						case byte[] bytes:
							var copy = into.TakeBytes( key, bytes.Length );
							bytes.CopyTo( copy, 0 );
							into.Replace( key, copy );
							break;
						case int n when !IsShared( value ): into.CopyBox( key, n ); break;
						case uint n: into.CopyBox( key, n ); break;
						case float n: into.CopyBox( key, n ); break;
						case Vector2 v: into.CopyBox( key, v ); break;
						case Vector3 v: into.CopyBox( key, v ); break;
						case Vector4 v: into.CopyBox( key, v ); break;
						case Vector2Int v: into.CopyBox( key, v ); break;
						case Matrix m: into.CopyBox( key, m ); break;
						default: into.Replace( key, value ); break;
					}
				}

				for ( int i = 0; i < combos.Slots; i++ )
				{
					if ( combos.At( i, out var key, out var value ) ) into.combos.Set( key, value );
				}
				into.Changed();
			}
		}
	}

	void CopyBox<T>( uint key, T value ) where T : struct
	{
		if ( values.TryGet( key, out var old ) && old is T same && EqualityComparer<T>.Default.Equals( same, value ) ) return;
		if ( TakeBox<T>( key ) is { } spare )
		{
			System.Runtime.CompilerServices.Unsafe.Unbox<T>( spare ) = value;
			Replace( key, spare );
		}
		else Replace( key, value );
	}

	// Two spare boxes per name retain both the last replacement and the value removed by Clear.
	readonly Dictionary<uint, (object First, object Second)> spareBoxes = new();

	// A spare box of the name's that holds a T, taken. Hold gate
	object TakeBox<T>( uint name ) where T : struct
	{
		if ( !spareBoxes.TryGetValue( name, out var spare ) ) return null;
		if ( spare.First is T )
		{
			if ( spare.Second is null ) spareBoxes.Remove( name );
			else spareBoxes[name] = (spare.Second, null);
			return spare.First;
		}

		if ( spare.Second is T )
		{
			spareBoxes[name] = (spare.First, null);
			return spare.Second;
		}

		return null;
	}

	// Caller holds the gate.
	void KeepBox( uint name, object box )
	{
		ref var spare = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( spareBoxes, name, out _ );
		if ( ReferenceEquals( spare.First, box ) || ReferenceEquals( spare.Second, box ) ) return;
		spare = spare.First is null ? (box, spare.Second) : (box, spare.First);
	}

	// Whether this is a pooled set (Recycle): read only by the pass using it, so its boxes are written in place
	bool pooled;

	internal override void Recycle()
	{
		lock ( gate )
		{
			pooled = true;
			ClearKeeping();
		}
	}

	public override void Clear()
	{
		lock ( gate ) ClearKeeping();
	}

	// Keep byte arrays and boxes for reuse. Caller holds the gate.
	void ClearKeeping()
	{
		for ( int i = 0; i < values.Slots; i++ )
		{
			if ( !values.At( i, out var key, out var value ) ) continue;
			if ( value is byte[] bytes ) KeepBytes( key, bytes );
			else if ( value is ValueType && !IsShared( value ) ) KeepBox( key, value );
		}

		values.Clear();
		combos.Clear();
		Changed();
	}
}

/// <summary>
/// Caches shader variants by mode and dynamic combos. Material objects use <see cref="Version"/> to detect changes to
/// shader inputs.
/// </summary>
internal sealed class BackendMaterial : GpuMaterial, IStreamDependent, IDrawingMaterial
{
	bool IDrawingMaterial.LetGo => LetGo;
	void IDrawingMaterial.Drawn() => Drawn();

	TextureHandle? IDrawingMaterial.Texture( string variable ) => Textures.TryGetValue( variable, out var texture ) ? texture?.Handle : null;

	Binding IDrawingMaterial.TextureBinding( Device gpu, ShaderDefaults defaults, in ShaderResource resource, bool immediate )
	{
		Textures.TryGetValue( resource.Variable.Name, out var texture );
		if ( !immediate ) return BackendContext.TextureBinding( gpu, defaults, texture, texture?.Layout ?? ImageLayout.Undefined, resource );
		var expected = resource.Dimension switch
		{
			SpirvImageDimension.Cube => TextureDimension.TextureCube,
			SpirvImageDimension.CubeArray => TextureDimension.TextureCubeArray,
			SpirvImageDimension.Texture3D => TextureDimension.Texture3D,
			SpirvImageDimension.Texture2DArray => TextureDimension.Texture2DArray,
			_ => TextureDimension.Texture2D,
		};
		if ( texture is null || texture.Dimension != expected || (texture.Samples > 1) != (resource.Dimension == SpirvImageDimension.Texture2DMS) ) return defaults.For( resource );
		return Binding.Sampled( resource.Binding, texture.Handle, resource.Variable.RenderStateId == 1 && gpu.InfoOf( texture.Handle ).Format.HasSrgb() );
	}

	// Variants by key, read without a lock by every recording thread: replaced whole under variantsGate when one is added
	Dictionary<string, ShaderVariant> variants = new();
	readonly object variantsGate = new();
	// Read without a lock by every recording thread (each material record asks for every constant): replaced whole, under valuesGate, when a value is set
	Dictionary<string, float[]> values;
	readonly object valuesGate = new();
	int version;

	public BackendMaterial( string name, ShaderFile shader, MaterialFile file, Dictionary<string, BackendTexture> textures, Dictionary<string, float[]> values = null )
	{
		Name = name;
		this.values = values ?? new( StringComparer.OrdinalIgnoreCase );
		Load( shader, file, textures );
	}

	void Load( ShaderFile shader, MaterialFile file, Dictionary<string, BackendTexture> textures )
	{
		Inputs = shader is null ? null : shaderInputs.GetValue( shader, static s => new ShaderInputs( s ) );
		File = file;
		Textures = textures ?? new( StringComparer.OrdinalIgnoreCase );
		Streamed();

		Features = FeatureValues( shader, file, featuresSetInCode );
		drawsTwoSided = TwoSidedValue( shader, file, featuresSetInCode, Features );
	}

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderFile, ShaderInputs> shaderInputs = new();

	/// <summary>
	/// The names and tokens used to choose a variant, in shader key order. The specialization attributes are the compiled
	/// programs' (<paramref name="specialization"/> when given: those and the module stages' too, <see cref="Widen"/>).
	/// </summary>
	internal sealed class ShaderInputs( ShaderFile shader, IEnumerable<string> specialization = null )
	{
		public readonly ShaderFile Shader = shader;

		public readonly (string Name, StringToken Token)[] Combos = new[] { ShaderProgramType.Vertex, ShaderProgramType.Pixel }
			.SelectMany( t => shader[t]?.DynamicCombos ?? [] )
			.Select( c => (c.Name, BackendContext.Token( c.Name )) ).ToArray();

		public readonly (string Name, StringToken Token)[] Specialization = (specialization ?? new[] { ShaderProgramType.Vertex, ShaderProgramType.Pixel, ShaderProgramType.Compute }
			.SelectMany( t => shader[t]?.Variables ?? [] )
			.Where( v => v.Register == RegisterType.Specialization && v.Source == VariableSource.Attribute && !string.IsNullOrEmpty( v.Attribute ) )
			.Select( v => v.Attribute )).Distinct( StringComparer.Ordinal )
			.Select( name => (name, BackendContext.Token( name )) ).ToArray();

		/// <summary>Whether a variant's choice reads this attribute.</summary>
		public bool Keys( string attribute )
		{
			foreach ( var (name, _) in Specialization )
			{
				if ( string.Equals( name, attribute, StringComparison.Ordinal ) ) return true;
			}

			return false;
		}
	}

	internal ShaderInputs Inputs { get => Volatile.Read( ref shaderInputsNow ); private set => Volatile.Write( ref shaderInputsNow, value ); }

	ShaderInputs shaderInputsNow;

	/// <summary>The shader, or null when there's no compiled one: draws with it are skipped.</summary>
	public ShaderFile Shader => Inputs?.Shader;

	/// <summary>The compiled material, or null for a material made from a shader.</summary>
	public MaterialFile File { get; private set; }

	/// <summary>The shader version the material was compiled for (<c>Source( ShaderVersion )</c>); 0 without a file.</summary>
	public int ShaderVersion => File?.ShaderVersion ?? 0;

	/// <summary>Feature values (<c>F_*</c>), by the shader's feature index.</summary>
	public int[] Features { get; private set; }

	/// <summary>Textures by shader variable (<c>g_tColor</c>).</summary>
	public Dictionary<string, BackendTexture> Textures { get; private set; }

	/// <summary>Moves on whenever a value, texture or the material itself changes.</summary>
	public int Version => Volatile.Read( ref version );

	/// <summary>
	/// Tracks changes that require new material objects. Value-only changes update constants through
	/// <see cref="ValuesVersion"/>.
	/// </summary>
	public int LayoutVersion => Volatile.Read( ref layoutVersion );

	/// <summary>Moves on whenever a value is set in code (<see cref="Set(string, float[])"/>).</summary>
	public int ValuesVersion => Volatile.Read( ref valuesVersion );

	int layoutVersion, valuesVersion;

	/// <summary>The material's value of a variable: set in code, else the compiled material's; null for the shader's default.</summary>
	public float[] Value( string variable ) => Volatile.Read( ref values ).TryGetValue( variable, out var value ) ? value : File?.Value( variable );

	/// <summary>Values set in code (<see cref="Set(string, float[])"/>), read without a lock.</summary>
	internal IReadOnlyDictionary<string, float[]> CodeValues => Volatile.Read( ref values );

	/// <summary>Set a variable's value in code, over the compiled material's, as <c>Material.Set</c> does.</summary>
	public void Set( string variable, float[] value )
	{
		lock ( valuesGate )
		{
			// The same values again (code that sets a material's values every frame) keep its material objects
			if ( values.TryGetValue( variable, out var current ) && !ReferenceEquals( current, value ) && current is not null && value is not null && current.AsSpan().SequenceEqual( value ) ) return;
			Store( variable, value );
		}

		Interlocked.Increment( ref valuesVersion );
		Interlocked.Increment( ref version );
	}

	/// <summary>
	/// <see cref="Set(string, float[])"/> from a span: the same values again change nothing and allocate nothing; changed ones
	/// are a new array, since what draws may still hold the old one.
	/// </summary>
	public void Set( string variable, ReadOnlySpan<float> value )
	{
		lock ( valuesGate )
		{
			// Replaced whole, as the recording threads read it without a lock
			if ( values.TryGetValue( variable, out var current ) && current is not null && current.AsSpan().SequenceEqual( value ) ) return;
			Store( variable, value.ToArray() );
		}

		Interlocked.Increment( ref valuesVersion );
		Interlocked.Increment( ref version );
	}

	/// <summary>
	/// Under valuesGate: a variable already held is set in place (one reference written, which lock-free readers see whole);
	/// a new one goes in a copy of the dictionary, swapped in, as adding to the one being read could resize it under them.
	/// </summary>
	void Store( string variable, float[] value )
	{
		if ( values.ContainsKey( variable ) ) values[variable] = value;
		else Volatile.Write( ref values, new Dictionary<string, float[]>( values, values.Comparer ) { [variable] = value } );
	}

	/// <summary>Set a texture variable (<c>g_tColor</c>), as <c>Material.Set</c> does with a texture.</summary>
	public void SetTexture( string variable, BackendTexture texture )
	{
		if ( Textures.TryGetValue( variable, out var current ) && ReferenceEquals( current, texture ) ) return;

		var textures = new Dictionary<string, BackendTexture>( Textures, StringComparer.OrdinalIgnoreCase ) { [variable] = texture };
		Textures = textures;
		Streamed();
		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
	}

	/// <summary>The texture sizes its draws ask for, for its streamed textures.</summary>
	internal MaterialAsks Asks { get; } = new();

	// Its streamed textures, which ask for mips through it
	void Streamed()
	{
		List<StreamedTexture> streamed = null;
		foreach ( var texture in Textures.Values )
		{
			if ( texture?.Stream is not { } stream ) continue;
			(streamed ??= new()).Add( stream );
		}

		Asks.Textures = streamed?.ToArray();
	}

	void IStreamDependent.TexturesChanged()
	{
		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
	}

	/// <summary>
	/// Take a material's new compiled form, after its file (or its shader) changed on disk: values set in code stay.
	/// Call between frames.
	/// </summary>
	public void Reload( ShaderFile shader, MaterialFile file, Dictionary<string, BackendTexture> textures )
	{
		lock ( variantsGate )
		{
			Volatile.Write( ref variants, new() );
			Volatile.Write( ref gpuDrivenVariants, new() );
			Load( shader, file, textures );
			needsLightProbe = 0;
			Volatile.Write( ref needsStencil, -1 );
			loads++;
		}

		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
		Restamp();
	}

	/// <summary>Moves on with every <see cref="Reload"/>, so a variant made from what was loaded before isn't kept.</summary>
	int loads;

	/// <summary>The library its device's draws take its variants from, which <see cref="NeedsStencil"/> reads.</summary>
	internal ShaderLibrary Library { get; set; }

	int needsStencil = -1;

	/// <summary>
	/// Set feature values (<c>F_*</c>) in code over the compiled material's, as <c>Material.SetFeature</c> does: the
	/// material's variants are made again with them, as native reloads its static combos. Call between frames.
	/// </summary>
	public void SetFeatures( IReadOnlyDictionary<string, int> features )
	{
		bool sidesChanged;
		lock ( variantsGate )
		{
			if ( SameFeatures( featuresSetInCode, features ) ) return;
			featuresSetInCode = features is { Count: > 0 } ? new Dictionary<string, int>( features, StringComparer.OrdinalIgnoreCase ) : null;
			var next = FeatureValues( Shader, File, featuresSetInCode );
			var twoSided = TwoSidedValue( Shader, File, featuresSetInCode, next );
			sidesChanged = twoSided != drawsTwoSided;
			if ( Features is { } current && current.AsSpan().SequenceEqual( next ) && !sidesChanged ) return;

			Volatile.Write( ref variants, new() );
			Volatile.Write( ref gpuDrivenVariants, new() );
			Features = next;
			drawsTwoSided = twoSided;
			needsLightProbe = 0;
			Volatile.Write( ref needsStencil, -1 );
			loads++;
		}

		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
		Restamp();

		// Which depth-only material its fast path takes, and whether it takes one: its features (an alpha test set in code) changed
		DepthOnlyMayHaveChanged();
	}

	// Feature values set in code (SetFeatures), over the file's
	Dictionary<string, int> featuresSetInCode;

	static bool SameFeatures( Dictionary<string, int> current, IReadOnlyDictionary<string, int> features )
	{
		if ( (current?.Count ?? 0) != (features?.Count ?? 0) ) return false;
		foreach ( var (name, value) in features ?? new Dictionary<string, int>() )
		{
			if ( current is null || !current.TryGetValue( name, out var known ) || known != value ) return false;
		}

		return true;
	}

	/// <summary>
	/// A material's feature values (<c>F_*</c>) by the shader's feature index, from its file, with those set in code
	/// (<paramref name="setInCode"/>) over them.
	/// </summary>
	internal static int[] FeatureValues( ShaderFile shader, MaterialFile file, IReadOnlyDictionary<string, int> setInCode = null )
	{
		var features = new int[shader?.Features?.StaticCombos.Length ?? 0];
		foreach ( var (parameter, value) in file?.Ints ?? new Dictionary<string, int>() )
		{
			var index = shader?.FeatureIndex( parameter ) ?? -1;
			if ( index >= 0 ) features[index] = value;
		}

		foreach ( var (parameter, value) in setInCode ?? new Dictionary<string, int>() )
		{
			var index = shader?.FeatureIndex( parameter ) ?? -1;
			if ( index >= 0 ) features[index] = value;
		}

		// The shader's feature rules, as native applies them to a material's values: Allow1( F_CLOTH_SHADING, F_METALNESS_TEXTURE )
		// keeps cloth when a material sets both (Needlestack's gloves)
		if ( shader?.Features is { } program ) ShaderRule.Apply( program.StaticRules, ShaderRuleType.Feature, features );
		return features;
	}

	/// <summary>The material key a two-sided material sets, whether or not its shader declares it.</summary>
	internal const string RenderBackfaces = "F_RENDER_BACKFACES";

	/// <summary>
	/// Whether a material draws both faces: its <c>F_RENDER_BACKFACES</c> among <paramref name="features"/> (after the shader's
	/// feature rules) when its shader declares it, else set in code over its file's: no shader has to declare it.
	/// </summary>
	internal static bool TwoSidedValue( ShaderFile shader, MaterialFile file, IReadOnlyDictionary<string, int> setInCode, int[] features )
	{
		var index = shader?.FeatureIndex( RenderBackfaces ) ?? -1;
		if ( index >= 0 && index < features.Length ) return features[index] != 0;

		int? value = null;
		foreach ( var (name, v) in file?.Ints ?? new Dictionary<string, int>() )
			if ( string.Equals( name, RenderBackfaces, StringComparison.OrdinalIgnoreCase ) ) value = v;
		foreach ( var (name, v) in setInCode ?? new Dictionary<string, int>() )
			if ( string.Equals( name, RenderBackfaces, StringComparison.OrdinalIgnoreCase ) ) value = v;
		return value is not null and not 0;
	}

	/// <summary>
	/// Its <c>F_RENDER_BACKFACES</c> (<see cref="TwoSidedValue"/>): every variant it draws with is two-sided
	/// (<see cref="ShaderVariant.TwoSided"/>), and its depth never takes the shared depth-only material, which culls.
	/// </summary>
	public override bool DrawsTwoSided => Volatile.Read( ref drawsTwoSided );

	bool drawsTwoSided;

	/// <summary>The modes <see cref="NeedsStencil"/> reads.</summary>
	internal static readonly string[] StencilModes = ["Forward", "Depth"];

	/// <summary>
	/// Read what <see cref="NeedsStencil"/> will for a material of <paramref name="shader"/> and <paramref name="file"/>, on a
	/// worker while it loads, so the first read on the main thread finds a pass module's lines preprocessed.
	/// </summary>
	internal static void ReadStencilAhead( ShaderLibrary library, ShaderFile shader, MaterialFile file )
	{
		if ( shader is null || StencilFromVariants ) return;
		var features = FeatureValues( shader, file );
		foreach ( var mode in StencilModes )
		{
			try
			{
				library.NeedsStencil( shader, mode, features );
			}
			catch ( Exception e ) when ( e is System.IO.InvalidDataException or KeyNotFoundException )
			{
				// Read again on the main thread, which skips it the same way
			}
		}
	}

	/// <summary>
	/// Whether <see cref="NeedsStencil"/> makes the forward and depth variants to read their state, as it did, rather than
	/// reading the state alone (<see cref="ShaderLibrary.PixelState(ShaderFile, string, ReadOnlySpan{int})"/>). For comparisons.
	/// </summary>
	public static bool StencilFromVariants { get; set; }

	/// <summary>
	/// Whether the forward or depth variant needs stencil with default dynamic combos. Cache the result until reload,
	/// except while the shader is recompiling.
	/// </summary>
	public override bool NeedsStencil
	{
		get
		{
			var known = Volatile.Read( ref needsStencil );
			if ( known >= 0 ) return known != 0;
			if ( Library is not { } library || Shader is null ) return false;

			ShaderFile shader;
			int[] features;
			lock ( variantsGate ) (shader, features) = (Shader, Features);

			var needs = false;
			var pending = false;
			using var zone = Zones.StencilCheck.Start();
			foreach ( var mode in StencilModes )
			{
				try
				{
					if ( StencilFromVariants )
					{
						needs |= Variant( library, mode, mode, static _ => null, static _ => null )?.State.NeedsStencil == true;
						continue;
					}

					needs |= library.NeedsStencil( shader, mode, features, out var upgrading );
					pending |= upgrading;
				}
				catch ( System.IO.InvalidDataException )
				{
					// A mode whose combo wasn't compiled doesn't draw
				}
			}

			if ( !pending ) Volatile.Write( ref needsStencil, needs ? 1 : 0 );
			return needs;
		}
	}

	/// <summary>A variant for a mode and dynamic combo values, made once.</summary>
	public ShaderVariant Variant( ShaderLibrary library, string mode, string key, Func<string, int?> combos, Func<string, int?> attributes )
		=> Variant( library, mode, key, combos, attributes, out _ );

	internal ShaderVariant Variant( ShaderLibrary library, string mode, string key, Func<string, int?> combos, Func<string, int?> attributes, out bool pending )
		=> Variant( library, mode, key, null, combos, attributes, out pending, out _ );

	/// <summary>
	/// If <paramref name="keyed"/> predates a change to the shader inputs, set <paramref name="stale"/> so the caller
	/// rebuilds the key before looking up a variant.
	/// </summary>
	internal ShaderVariant Variant( ShaderLibrary library, string mode, string key, ShaderInputs keyed, Func<string, int?> combos, Func<string, int?> attributes, out bool pending, out bool stale )
	{
		pending = false;
		// Read the map before the inputs to pair with Widen, which publishes new inputs before clearing the map.
		if ( Volatile.Read( ref variants ).TryGetValue( key, out var known ) )
		{
			stale = keyed is not null && !ReferenceEquals( keyed, Volatile.Read( ref shaderInputsNow ) );
			return stale ? null : known;
		}

		ShaderFile shader;
		int[] features;
		int loaded;
		bool twoSided;
		ShaderInputs inputs;
		lock ( variantsGate ) (shader, features, loaded, twoSided, inputs) = (Shader, Features, loads, drawsTwoSided, Inputs);
		stale = keyed is not null && !ReferenceEquals( keyed, inputs );
		if ( stale ) return null;

		// Resolve outside the lock because shader combos and attributes take their own locks. Cache only the final module
		// variant.
		ShaderVariant variant;
		var asked = new AskedAttributes( inputs, attributes );
		using ( Zones.VariantLoad.Start() ) variant = library.Variant( shader, mode, features, combos, attributes is null ? null : asked.Lookup, false, out pending );
		if ( twoSided ) variant = variant?.TwoSided;
		if ( pending && variant is null ) compilingOnThisThread = true;
		if ( Widen( inputs, asked.Missing ) ) return variant;
		return pending ? variant : Keep( ref variants, key, variant, loaded );
	}

	/// <summary>
	/// Module stages may read specialization attributes absent from the compiled shader's input list. Record those reads so
	/// the key includes them.
	/// </summary>
	sealed class AskedAttributes( ShaderInputs inputs, Func<string, int?> attributes )
	{
		public List<string> Missing;

		public int? Lookup( string name )
		{
			if ( inputs is not null && !inputs.Keys( name ) && !(Missing ??= []).Contains( name ) ) Missing.Add( name );
			return attributes?.Invoke( name );
		}
	}

	/// <summary>
	/// Extend the variant key with newly observed attributes. A true result prevents caching the current variant under its
	/// old key.
	/// </summary>
	internal bool Widen( ShaderInputs inputs, List<string> missing )
	{
		if ( missing is null || inputs is null ) return false;

		lock ( variantsGate )
		{
			if ( !ReferenceEquals( Inputs, inputs ) ) return true;

			// Another material of the shader may have widened it already
			ShaderInputs widened;
			lock ( shaderInputs )
			{
				if ( !shaderInputs.TryGetValue( inputs.Shader, out widened ) || ReferenceEquals( widened, inputs ) || !missing.TrueForAll( widened.Keys ) )
				{
					widened = new ShaderInputs( inputs.Shader, inputs.Specialization.Select( s => s.Name ).Concat( missing ) );
					shaderInputs.AddOrUpdate( inputs.Shader, widened );
				}
			}

			Inputs = widened;
			Volatile.Write( ref variants, new() );
			Volatile.Write( ref gpuDrivenVariants, new() );
			Volatile.Write( ref needsStencil, -1 );
			loads++;
		}

		Interlocked.Increment( ref layoutVersion );
		Interlocked.Increment( ref version );
		Restamp();
		return true;
	}

	[ThreadStatic] static bool compilingOnThisThread;

	/// <summary>Report and clear this thread's pending-module flag so a skipped draw can use a stand-in.</summary>
	internal static bool TakeCompiling()
	{
		var was = compilingOnThisThread;
		compilingOnThisThread = false;
		return was;
	}

	Dictionary<string, ShaderVariant> gpuDrivenVariants = new();

	/// <summary>Whether a variant is kept under <paramref name="key"/> (<paramref name="gpuDriven"/>: a GPU-driven one), for tests.</summary>
	internal bool Keeps( string key, bool gpuDriven = false ) => Volatile.Read( ref gpuDriven ? ref gpuDrivenVariants : ref variants ).ContainsKey( key );

	/// <summary>Add a variant made from load <paramref name="loaded"/> to a map, unless another got there first: the one kept.</summary>
	ShaderVariant Keep( ref Dictionary<string, ShaderVariant> map, string key, ShaderVariant variant, int loaded )
	{
		lock ( variantsGate )
		{
			if ( loaded != loads ) return variant;
			if ( map.TryGetValue( key, out var known ) ) return known;
			Volatile.Write( ref map, new Dictionary<string, ShaderVariant>( map ) { [key] = variant } );
			return variant;
		}
	}

	/// <summary>
	/// The same variant from the shader's GPU-driven file (<see cref="ShaderLibrary.GpuDriven"/>), made once; null when
	/// there's none or it lacks the combo.
	/// </summary>
	public ShaderVariant GpuDrivenVariant( ShaderLibrary library, string mode, string key, Func<string, int?> combos, Func<string, int?> attributes )
		=> GpuDrivenVariant( library, mode, key, combos, attributes, out _ );

	internal ShaderVariant GpuDrivenVariant( ShaderLibrary library, string mode, string key, Func<string, int?> combos, Func<string, int?> attributes, out bool pending )
		=> GpuDrivenVariant( library, mode, key, null, combos, attributes, out pending, out _ );

	/// <summary><see cref="GpuDrivenVariant(ShaderLibrary, string, string, Func{string, int?}, Func{string, int?})"/> for a key made from <paramref name="keyed"/>, as <see cref="Variant(ShaderLibrary, string, string, ShaderInputs, Func{string, int?}, Func{string, int?}, out bool, out bool)"/>.</summary>
	internal ShaderVariant GpuDrivenVariant( ShaderLibrary library, string mode, string key, ShaderInputs keyed, Func<string, int?> combos, Func<string, int?> attributes, out bool pending, out bool stale )
	{
		pending = false;
		// Read the map before the inputs to match Widen's publication order.
		if ( Volatile.Read( ref gpuDrivenVariants ).TryGetValue( key, out var known ) )
		{
			stale = keyed is not null && !ReferenceEquals( keyed, Volatile.Read( ref shaderInputsNow ) );
			return stale ? null : known;
		}

		ShaderFile shader;
		int[] features;
		int loaded;
		bool twoSided;
		ShaderInputs inputs;
		lock ( variantsGate ) (shader, features, loaded, twoSided, inputs) = (Shader, Features, loads, drawsTwoSided, Inputs);
		stale = keyed is not null && !ReferenceEquals( keyed, inputs );
		if ( stale ) return null;

		ShaderVariant variant;
		var asked = new AskedAttributes( inputs, attributes );
		try
		{
			variant = library.Variant( shader, mode, features, combos, attributes is null ? null : asked.Lookup, gpuDriven: true, out pending );
			if ( twoSided ) variant = variant?.TwoSided;
			if ( pending ) return variant;
		}
		catch ( System.IO.InvalidDataException )
		{
			pending = false;
			variant = null;
		}

		if ( Widen( inputs, asked.Missing ) ) return variant;
		return Keep( ref gpuDrivenVariants, key, variant, loaded );
	}

	bool Feature( string name ) => Shader?.FeatureIndex( name ) is int index && index >= 0 && Features[index] != 0;

	/// <summary>A feature that's set and selects code in its shader (<see cref="ShaderFile.FeatureSelectsCode"/>).</summary>
	bool FeatureInUse( string name ) => Feature( name ) && Shader.FeatureSelectsCode( Shader.FeatureIndex( name ) );

	public override string Name { get; }
	/// <summary>
	/// Reads the shader's translucency attribute or a feature that selects shader code. Declared but unused features do not
	/// affect blending.
	/// </summary>
	public override bool IsTranslucent
	{
		get
		{
			// High bits identify the load. Low bits encode unknown (0), false (1) or true (2).
			var known = Volatile.Read( ref translucent );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (FeatureInUse( "F_TRANSLUCENT" ) || FeatureInUse( "F_ADDITIVE_BLEND" ) || Attribute( "translucent", false ) ? 2L : 1L);
				Volatile.Write( ref translucent, known );
			}

			return (known & 3) == 2;
		}
	}

	long translucent;

	/// <summary>
	/// Reads the alpha-test feature or shader attribute. Depth draws must preserve pixel clipping so colour draws pass the
	/// equal-depth test.
	/// </summary>
	public override bool IsAlphaTest
	{
		get
		{
			var known = Volatile.Read( ref alphaTest );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (Feature( "F_ALPHA_TEST" ) || Attribute( "alphatest", false ) ? 2L : 1L);
				Volatile.Write( ref alphaTest, known );
			}

			return (known & 3) == 2;
		}
	}

	long alphaTest;

	/// <summary>
	/// Whether its GPU-driven draws dither a LOD cross-fade: an opaque material whose pixel shader clips and whose shader says
	/// it clips the fade itself, <c>BoolAttribute( DithersLodFade, true )</c> (its embedded GPU-driven form hands it
	/// <c>s_BorealisLodFade</c>, see EmbeddedGpuDriven). Worked out once per load, as <see cref="IsAlphaTest"/>.
	/// </summary>
	public override bool DithersLodFade
	{
		get
		{
			if ( !IsAlphaTest || IsTranslucent ) return false;
			var known = Volatile.Read( ref dithersLodFade );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (Attribute( "DithersLodFade", false ) ? 2L : 1L);
				Volatile.Write( ref dithersLodFade, known );
			}

			return (known & 3) == 2;
		}
	}

	long dithersLodFade;
	public override bool ReadsFrameBuffer => Attribute( "bWantsFBCopyTexture", false );

	/// <summary>
	/// Shaders that declare plain vertex transforms can share the depth-only material. Other shaders need their own depth
	/// program to match the colour pass.
	/// </summary>
	public override bool ShadowFastPath
	{
		get
		{
			if ( Shader is null || IsTranslucent || IsAlphaTest ) return false;
			var known = Volatile.Read( ref fastPath );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (Attribute( "ShadowFastPath", false ) ? 2L : 1L);
				Volatile.Write( ref fastPath, known );
			}

			return (known & 3) == 2;
		}
	}

	long fastPath;

	/// <summary>
	/// Whether its shader declares its vertices animate, <c>BoolAttribute( AnimatesVertices, true )</c> (under a feature, as
	/// <c>#if F_FOLIAGE_ANIMATION</c>, for the material's features), or the compiled material sets it. Worked out once per load.
	/// </summary>
	public override bool? AnimatesVertices
	{
		get
		{
			if ( Shader is null ) return false;
			var known = Volatile.Read( ref animatesVertices );
			if ( (known & 3) == 0 || (int)(known >> 2) != loads )
			{
				known = ((long)loads << 2) | (Attribute( "AnimatesVertices", false ) ? 2L : 1L);
				Volatile.Write( ref animatesVertices, known );
			}

			return (known & 3) == 2;
		}
	}

	long animatesVertices;

	/// <summary>Whether the shader samples sun shadows away from depth surfaces, subject to the compiled material's override.</summary>
	internal override bool ReadsSunShadowsOffSurfaces
		=> File?.IntAttributes is { } own && own.TryGetValue( ShaderDeclarations.ReadsSunShadowsOffSurfaces, out var set ) ? set != 0 : ShaderDeclarations.ReadsSunShadows( Shader );

	public override bool NeedsLightProbe
	{
		get
		{
			// Worked out once (0 until then, 1 no, 2 yes), as the draw loop asks for every draw
			var known = Volatile.Read( ref needsLightProbe );
			if ( known == 0 ) Volatile.Write( ref needsLightProbe, known = Attribute( "NeedsLightProbe", true ) && Attribute( "UsesBakedLightingFromProbe", true ) ? 2 : 1 );
			return known == 2;
		}
	}

	int needsLightProbe;

	/// <summary>
	/// A material that names a shader alias (<c>complex</c>, <c>simple</c>) and doesn't set <c>NeedsLightProbe</c> itself,
	/// drawn as a shader that needs a probe: the engine's flags miss it (<see cref="GpuMaterial.NeedsUnflaggedLightProbe"/>).
	/// </summary>
	internal override bool NeedsUnflaggedLightProbe => ProbeAttributeFromAlias( File ) && NeedsLightProbe;

	/// <summary>
	/// Whether the engine reads <c>NeedsLightProbe</c> for a compiled material from an alias's compiled shader: the material
	/// names a shader alias (<see cref="ShaderAliases"/>) and doesn't set the attribute itself.
	/// </summary>
	internal static bool ProbeAttributeFromAlias( MaterialFile file )
	{
		if ( file is not { Shader: { Length: > 0 } named } || file.IntAttributes?.ContainsKey( "NeedsLightProbe" ) == true ) return false;
		// A moved shader (ShaderAliases.Moved) is still itself, only found elsewhere
		var path = ShaderAliases.ResolveMoved( SurfaceShaders.ShaderPath( named ) );
		return !string.Equals( ShaderAliases.Resolve( path ), path, StringComparison.Ordinal );
	}

	/// <summary>
	/// A bool attribute of the material as native's <c>GetBoolAttributeOrDefault</c> reads it: the compiled material's,
	/// else what its shader's forward static combos export (<c>BoolAttribute( NeedsLightProbe, ... )</c>).
	/// </summary>
	internal bool Attribute( string name, bool fallback )
	{
		if ( File?.IntAttributes is { } own && own.TryGetValue( name, out var set ) ) return set != 0;
		if ( Shader is not { } shader || (shader.Mode( "Forward" ) ?? shader.Mode( "VrForward" )) is not { } mode ) return fallback;

		foreach ( var type in (ReadOnlySpan<ShaderProgramType>)[ShaderProgramType.Features, ShaderProgramType.Vertex, ShaderProgramType.Pixel] )
		{
			if ( shader[type] is not { } program ) continue;
			var id = shader.StaticComboId( program, mode, Features );
			if ( !program.HasCombo( id ) ) continue;

			StaticCombo combo;
			try
			{
				combo = program.LoadCombo( id );
			}
			catch ( System.IO.InvalidDataException )
			{
				continue;
			}

			foreach ( var attribute in combo.Attributes )
			{
				if ( attribute.Value is bool value && string.Equals( attribute.Name, name, StringComparison.OrdinalIgnoreCase ) ) return value;
			}
		}

		return fallback;
	}

	/// <summary>A material's bool attribute: a surface answers as the material it stands in for.</summary>
	internal static bool BoolAttribute( GpuMaterial material, string name, bool fallback = false ) => material switch
	{
		BackendMaterial m => m.Attribute( name, fallback ),
		SurfaceMaterial s => s.Attribute( name, fallback ),
		_ => fallback,
	};

	public override ulong SimilarityKey => (ulong)(Shader?.Name.GetHashCode() ?? 0);

	/// <summary>Drop its material objects and their sets. It still draws if it's used again (shared materials are).</summary>
	public override void Dispose() => Disposing?.Invoke( this );

	/// <summary>Called when it's disposed, so the device can drop what it made for it.</summary>
	internal Action<BackendMaterial> Disposing;
}

/// <summary>
/// One vertex of a <see cref="BackendMesh"/>: position, normal, uv and tangent (u direction and v sign); the tangent is
/// worked out from the uvs when it's left zero.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
public struct MeshVertex( Vector3 position, Vector3 normal, Vector2 uv )
{
	/// <summary>Position in the mesh's space.</summary>
	public Vector3 Position = position;

	/// <summary>Unit normal.</summary>
	public Vector3 Normal = normal;

	/// <summary>Texture coordinates.</summary>
	public Vector2 Uv = uv;

	/// <summary>Tangent along u, and the sign of v's direction relative to normal x tangent.</summary>
	public Vector4 Tangent;
}

/// <summary>
/// Geometry from raw vertex and index data, in a vertex and an index buffer on the GPU.
/// </summary>
public sealed class BackendMesh : GpuMesh, IBackendGeometry
{
	internal BufferHandle Vertices { get; }
	internal BufferHandle Indices { get; }
	internal IndexFormat IndexFormat { get; }

	readonly string name;
	readonly DrawGeometry geometry;

	/// <summary>Position, normal, uv and tangent, as <see cref="MeshVertex"/> lays them out.</summary>
	internal static readonly VertexLayout Layout = new( Marshal.SizeOf<MeshVertex>(),
	[
		new( VertexSemantic.Position, 0, VertexFormat.Float3, 0 ),
		new( VertexSemantic.Normal, 0, VertexFormat.Float3, 12 ),
		new( VertexSemantic.TexCoord, 0, VertexFormat.Float2, 24 ),
		new( VertexSemantic.TexCoord, 1, VertexFormat.Float2, 24 ),
		new( VertexSemantic.Tangent, 0, VertexFormat.Float4, 32 ),
	] );

	BackendMesh( BufferHandle vertices, BufferHandle indices, IndexFormat format, string name, PooledGeometry? pooled, VertexLayout layout = null )
	{
		Vertices = vertices;
		Indices = indices;
		IndexFormat = format;
		this.name = name;
		geometry = new DrawGeometry( vertices, 0, indices, 0, format, 0, layout ?? Layout, UncompressedTangentFrame: true, pooled );
	}

	DrawGeometry IBackendGeometry.For( int mesh, int drawCall ) => geometry;

	/// <inheritdoc/>
	public override string Name => name;

	/// <summary>
	/// Create a single triangle draw with 32-bit indices, computing missing tangents from UVs. Device-lifetime meshes can
	/// bypass pooled pages with <paramref name="pooled"/>.
	/// </summary>
	public static RenderMesh Create( BackendDevice device, ReadOnlySpan<MeshVertex> vertices, ReadOnlySpan<uint> indices, GpuMaterial material, string name, bool pooled = true )
	{
		ArgumentOutOfRangeException.ThrowIfZero( vertices.Length );
		ArgumentOutOfRangeException.ThrowIfZero( indices.Length );

		var data = vertices.ToArray();
		ComputeTangents( data, indices );

		var gpu = device.Gpu;
		var vertexBuffer = gpu.CreateBuffer( new BufferInfo { Size = data.Length * Marshal.SizeOf<MeshVertex>(), Usage = BufferUsage.Vertex, Name = $"{name} vertices" } );
		var indexBuffer = gpu.CreateBuffer( new BufferInfo { Size = indices.Length * 4L, Usage = BufferUsage.Index, Name = $"{name} indices" } );
		gpu.WriteBuffer<MeshVertex>( vertexBuffer, data );
		gpu.WriteBuffer( indexBuffer, indices );

		var mins = data[0].Position;
		var maxs = data[0].Position;
		foreach ( var v in data )
		{
			mins = Vector3.Min( mins, v.Position );
			maxs = Vector3.Max( maxs, v.Position );
		}

		// In the GPU-driven pages too, when the device keeps them
		PooledGeometry? inPages = null;
		if ( pooled && device.GpuDrivenTables is { } tables )
		{
			var (slot, offset) = tables.AddVertices( MemoryMarshal.AsBytes( data.AsSpan() ) );
			var (page, pageSlot, first) = tables.AddIndices( MemoryMarshal.AsBytes( indices ), IndexFormat.UInt32 );
			// And its positions alone, for the ids prepass's draws of it
			var positions = new float[data.Length * 3];
			for ( int i = 0; i < data.Length; i++ )
			{
				positions[i * 3] = data[i].Position.x;
				positions[i * 3 + 1] = data[i].Position.y;
				positions[i * 3 + 2] = data[i].Position.z;
			}

			var (_, positionOffset, positionSlot) = tables.AddVertexStream( MemoryMarshal.AsBytes( positions.AsSpan() ) );
			var positionsRecord = tables.Geometry( positionSlot, positionOffset, device.Layout( BackendModel.PositionLayout ), data.Length );
			var full = tables.Geometry( slot, offset, device.Layout( Layout ), data.Length );
			tables.SamePositions( positionsRecord, full );
			var (positionPage, positionOffsetInPage) = tables.PositionStream( full );
			inPages = new PooledGeometry( full, page, pageSlot, first, IndexFormat.UInt32, positionsRecord, data.Length, positionPage, positionOffsetInPage );
		}

		var geometry = new BackendMesh( vertexBuffer, indexBuffer, IndexFormat.UInt32, name, inPages );
		var draw = new RenderMesh.Draw( 0, 0, 0, indices.Length, data.Length, 0, material );
		return new RenderMesh( geometry, new BBox( mins, maxs ), [[draw]] );
	}

	/// <summary>
	/// Create a single triangle draw with a custom vertex layout and explicit bounds. Its buffers are outside the
	/// GPU-driven pages.
	/// </summary>
	internal static RenderMesh Create<T>( BackendDevice device, ReadOnlySpan<T> vertices, VertexLayout layout, ReadOnlySpan<uint> indices, BBox bounds, GpuMaterial material, string name ) where T : unmanaged
	{
		ArgumentOutOfRangeException.ThrowIfZero( vertices.Length );
		ArgumentOutOfRangeException.ThrowIfZero( indices.Length );

		var gpu = device.Gpu;
		var vertexBuffer = gpu.CreateBuffer( new BufferInfo { Size = vertices.Length * (long)Marshal.SizeOf<T>(), Usage = BufferUsage.Vertex, Name = $"{name} vertices" } );
		var indexBuffer = gpu.CreateBuffer( new BufferInfo { Size = indices.Length * 4L, Usage = BufferUsage.Index, Name = $"{name} indices" } );
		gpu.WriteBuffer( vertexBuffer, vertices );
		gpu.WriteBuffer( indexBuffer, indices );

		var geometry = new BackendMesh( vertexBuffer, indexBuffer, IndexFormat.UInt32, name, null, layout );
		var draw = new RenderMesh.Draw( 0, 0, 0, indices.Length, vertices.Length, 0, material );
		return new RenderMesh( geometry, bounds, [[draw]] );
	}

	/// <summary>
	/// Per-vertex tangents from each triangle's uv derivatives, for vertices whose tangent is zero.
	/// </summary>
	static void ComputeTangents( MeshVertex[] vertices, ReadOnlySpan<uint> indices )
	{
		var tangents = new Vector3[vertices.Length];
		var bitangents = new Vector3[vertices.Length];
		for ( int i = 0; i + 2 < indices.Length; i += 3 )
		{
			var (a, b, c) = ((int)indices[i], (int)indices[i + 1], (int)indices[i + 2]);
			var e1 = vertices[b].Position - vertices[a].Position;
			var e2 = vertices[c].Position - vertices[a].Position;
			var d1 = vertices[b].Uv - vertices[a].Uv;
			var d2 = vertices[c].Uv - vertices[a].Uv;
			var det = d1.x * d2.y - d2.x * d1.y;
			if ( MathF.Abs( det ) < 1e-12f ) continue;
			var r = 1 / det;
			var t = (e1 * d2.y - e2 * d1.y) * r;
			var bt = (e2 * d1.x - e1 * d2.x) * r;
			foreach ( var v in (ReadOnlySpan<int>)[a, b, c] )
			{
				tangents[v] += t;
				bitangents[v] += bt;
			}
		}

		for ( int i = 0; i < vertices.Length; i++ )
		{
			ref var v = ref vertices[i];
			if ( v.Tangent != default ) continue;

			var n = v.Normal;
			var t = tangents[i] - n * Vector3.Dot( n, tangents[i] );
			if ( t.LengthSquared < 1e-12f ) t = MathF.Abs( n.z ) < 0.9f ? Vector3.Cross( Vector3.Up, n ) : Vector3.Cross( Vector3.Forward, n );
			t = t.Normal;
			var sign = Vector3.Dot( Vector3.Cross( n, t ), bitangents[i] ) < 0 ? -1f : 1f;
			v.Tangent = new Vector4( t.x, t.y, t.z, sign );
		}
	}
}
