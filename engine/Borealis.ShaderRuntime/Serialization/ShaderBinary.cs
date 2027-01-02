using System.IO;

namespace Borealis.Slang;

/// <summary>
/// Compiled shader records shared by the runtime archive and the compiler cache. SPIR-V as bytes, everything else field by field; stages shared between a
/// shader's passes are written once. Paths aren't written: the reader gives them.
/// </summary>
internal static class ShaderBinary
{
	/// <summary>Raised with any change to what's written, or to what's read into it (2: annotations' nested parentheses).</summary>
	public const int Format = 2;

	public static void WriteShader( BinaryWriter w, CompiledShader shader, Func<byte[], int> blob = null )
	{
		w.Write( (byte)shader.Tier );
		Str( w, shader.Name );
		Str( w, blob is null ? shader.Generated : null );
		Str( w, shader.GpuDrivenError );
		Layout( w, shader.Material );

		var stages = new List<CompiledStage>();
		int Index( CompiledStage stage )
		{
			if ( stage is null ) return -1;
			var at = stages.IndexOf( stage );
			if ( at >= 0 ) return at;
			stages.Add( stage );
			return stages.Count - 1;
		}

		var passes = shader.Passes.Select( p => (p.Key, Vertex: Index( p.Value.Vertex ), Pixel: Index( p.Value.Pixel )) ).ToList();
		w.Write( stages.Count );
		foreach ( var stage in stages ) Stage( w, stage, blob );
		w.Write( passes.Count );
		foreach ( var (name, vertex, pixel) in passes )
		{
			Str( w, name );
			w.Write( vertex );
			w.Write( pixel );
		}

		// Keep hooks last so readers can ignore the extension and entries without it can recover vertex hooks from the instance file.
		w.Write( HooksTag );
		w.Write( (int)shader.Hooks );
		if ( blob is not null ) Metadata( w, shader.Metadata );
	}

	/// <summary>Marks the surface hooks written after a shader's passes ("HOOK").</summary>
	const int HooksTag = 0x4B4F4F48;

	/// <summary>Optional hook metadata following the passes.</summary>
	static SurfaceHooks? Hooks( BinaryReader r )
	{
		try
		{
			return r.ReadInt32() == HooksTag ? (SurfaceHooks)r.ReadInt32() : null;
		}
		catch ( EndOfStreamException )
		{
			return null;
		}
	}

	/// <summary>
	/// Read a compiled shader. If the entry omits hook metadata, use <paramref name="declared"/> when available,
	/// which the compiler cache can use to interpret a legacy instance file.
	/// </summary>
	public static CompiledShader ReadShader( BinaryReader reader, string path, IReadOnlyList<string> dependencies, bool offline, Func<string, SurfaceHooks> declared = null, byte[][] blobs = null )
	{
		using var r = Bounded( reader );
		var tier = (ShaderTier)r.ReadByte();
		var name = Str( r );
		var generated = Str( r );
		var gpuDrivenError = Str( r );
		var layout = Layout( r );
		var stages = new CompiledStage[Count( r, SmallestStage )];
		for ( int i = 0; i < stages.Length; i++ ) stages[i] = Stage( r, blobs );
		var passes = new Dictionary<string, CompiledPass>();
		var count = Count( r, 9 );
		for ( int i = 0; i < count; i++ )
		{
			var pass = Str( r );
			var vertex = r.ReadInt32();
			var pixel = r.ReadInt32();
			passes[pass] = new CompiledPass { Name = pass, Vertex = vertex >= 0 ? stages[vertex] : null, Pixel = pixel >= 0 ? stages[pixel] : null };
		}

		return new CompiledShader
		{
			Name = name,
			Tier = tier,
			Path = path,
			Material = layout,
			Passes = passes,
			Generated = generated,
			Hooks = Hooks( r ) ?? declared?.Invoke( generated ) ?? SurfaceHooks.None,
			Metadata = blobs is null ? null : Metadata( r ),
			GpuDrivenError = gpuDrivenError,
			Dependencies = dependencies,
			FromCache = true,
			Offline = offline,
		};
	}

	public static void WritePassStage( BinaryWriter w, CompiledPassStage stage )
	{
		Stage( w, stage.Stage );
		w.Write( stage.ThreadGroupSize.X );
		w.Write( stage.ThreadGroupSize.Y );
		w.Write( stage.ThreadGroupSize.Z );
	}

	public static CompiledPassStage ReadPassStage( BinaryReader reader, IReadOnlyList<string> dependencies, bool offline )
	{
		using var r = Bounded( reader );
		var stage = Stage( r );
		return new CompiledPassStage { Stage = stage, ThreadGroupSize = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32()), Dependencies = dependencies, FromCache = true, Offline = offline };
	}

	static void Stage( BinaryWriter w, CompiledStage stage, Func<byte[], int> blob = null )
	{
		w.Write( (byte)stage.Stage );
		Str( w, stage.Entry );
		if ( blob is not null ) w.Write( blob( stage.Spirv ) );
		else
		{
			w.Write( stage.Spirv.Length );
			w.Write( stage.Spirv );
		}
		List( w, stage.Bindings, b =>
		{
			Str( w, b.Variable );
			w.Write( b.Set );
			w.Write( b.Binding );
			w.Write( (byte)b.Kind );
			w.Write( b.Count );
			w.Write( (byte)b.Shape );
			Annotations( w, b.Annotations );
			w.Write( b.Size );
		} );
		w.Write( stage.Globals is not null );
		if ( stage.Globals is { } g )
		{
			w.Write( g.Set );
			w.Write( g.Binding );
			w.Write( g.Size );
			List( w, g.Members, m =>
			{
				Str( w, m.Name );
				w.Write( m.Offset );
				w.Write( (byte)m.Kind );
				w.Write( m.Components );
				Annotations( w, m.Annotations );
			} );
		}

		List( w, stage.Inputs, i =>
		{
			w.Write( i.Location );
			Str( w, i.Semantic );
			w.Write( i.SemanticIndex );
			w.Write( (byte)i.Kind );
			w.Write( i.Components );
			Str( w, i.Field );
		} );
		List( w, stage.Specializations, s =>
		{
			w.Write( s.Id );
			Str( w, s.Name );
			Annotations( w, s.Annotations );
		} );
	}

	static CompiledStage Stage( BinaryReader r, byte[][] blobs = null )
	{
		var kind = (StageKind)r.ReadByte();
		var entry = Str( r );
		var spirv = blobs is null ? r.ReadBytes( Count( r, 1 ) ) : Blob( r.ReadInt32(), blobs );
		var bindings = List( r, 20, () => new ShaderBinding( Str( r ), r.ReadInt32(), r.ReadInt32(), (BindingKind)r.ReadByte(), r.ReadInt32(), (TextureShape)r.ReadByte(), Annotations( r ) ) { Size = r.ReadInt32() } );
		GlobalConstants globals = null;
		if ( r.ReadBoolean() )
		{
			var (set, binding, size) = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
			globals = new GlobalConstants( set, binding, size, List( r, 11, () => new GlobalMember( Str( r ), r.ReadInt32(), (ScalarKind)r.ReadByte(), r.ReadInt32(), Annotations( r ) ) ) );
		}

		var inputs = List( r, 15, () => new VertexInputSlot( r.ReadInt32(), Str( r ), r.ReadInt32(), (ScalarKind)r.ReadByte(), r.ReadInt32() ) { Field = Str( r ) } );
		var specializations = List( r, 6, () => new SpecializationSlot( r.ReadInt32(), Str( r ), Annotations( r ) ) );
		return new CompiledStage { Stage = kind, Entry = entry, Spirv = spirv, Bindings = bindings, Globals = globals, Inputs = inputs, Specializations = specializations };
	}

	static byte[] Blob( int index, byte[][] blobs ) => index >= 0 && index < blobs.Length
		? blobs[index] : throw new InvalidDataException( "Invalid surface SPIR-V index." );

	static void Layout( BinaryWriter w, MaterialLayout layout )
	{
		w.Write( layout is not null );
		if ( layout is null ) return;
		Str( w, layout.Type );
		w.Write( layout.Size );
		var state = layout.RenderState;
		w.Write( state is not null );
		if ( state is not null )
		{
			w.Write( (byte)state.Blend );
			w.Write( (sbyte)(state.DepthWrite is { } depthWrite ? (depthWrite ? 1 : 0) : -1) );
			w.Write( state.DepthTest );
			w.Write( state.DepthBias );
			w.Write( state.SlopeDepthBias );
			w.Write( state.TwoSided );
			w.Write( state.AlphaTest );
			w.Write( state.Translucent );
		}

		List( w, layout.Fields, f =>
		{
			Str( w, f.Name );
			w.Write( (byte)f.Kind );
			w.Write( f.Components );
			w.Write( f.Offset );
			Floats( w, f.Default );
			Str( w, f.Group );
			OptionalFloat( w, f.Min );
			OptionalFloat( w, f.Max );
			w.Write( f.Srgb );
			w.Write( f.Opacity );
			Str( w, f.Source );
			w.Write( f.Specialize );
			List( w, f.RenderStates, s =>
			{
				w.Write( (byte)s.State );
				w.Write( s.Values is not null );
				if ( s.Values is null ) return;
				w.Write( s.Values.Length );
				foreach ( var v in s.Values ) w.Write( v );
			} );
		} );
	}

	static MaterialLayout Layout( BinaryReader r )
	{
		if ( !r.ReadBoolean() ) return null;
		var type = Str( r );
		var size = r.ReadInt32();
		SurfaceRenderDefaults state = null;
		if ( r.ReadBoolean() )
		{
			var blend = (SurfaceBlend)r.ReadByte();
			var depthWrite = r.ReadSByte();
			state = new SurfaceRenderDefaults( blend, depthWrite < 0 ? null : depthWrite == 1, r.ReadBoolean(), r.ReadSingle(), r.ReadSingle(), r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean() );
		}

		var fields = List( r, 25, () =>
		{
			var field = new MaterialField( Str( r ), (MaterialFieldKind)r.ReadByte(), r.ReadInt32(), r.ReadInt32(), Floats( r ), Str( r ), OptionalFloat( r ), OptionalFloat( r ), r.ReadBoolean() );
			var opacity = r.ReadBoolean();
			var source = Str( r );
			var specialize = r.ReadBoolean();
			var states = List( r, 2, () =>
			{
				var kind = (SurfaceStateKind)r.ReadByte();
				int[] values = null;
				if ( r.ReadBoolean() )
				{
					values = new int[Count( r, 4 )];
					for ( int i = 0; i < values.Length; i++ ) values[i] = r.ReadInt32();
				}

				return new SurfaceStateRule( kind, values );
			} );
			return field with { Opacity = opacity, Source = source, Specialize = specialize, RenderStates = states };
		} );

		return new MaterialLayout { Type = type, Size = size, Fields = fields, RenderState = state ?? SurfaceRenderDefaults.None };
	}

	static void Metadata( BinaryWriter w, SurfaceMaterialMetadata metadata )
	{
		w.Write( metadata is not null );
		if ( metadata is null ) return;
		List( w, metadata.Rules, rules => List( w, rules.Rules, rule =>
		{
			Str( w, rule.Kind );
			w.Write( rule.Count );
			List( w, rule.Arguments, a => { Str( w, a.Feature ); w.Write( a.Value ); } );
		} ) );
		w.Write( metadata.Features.Length );
		for ( var i = 0; i < metadata.Features.Length; i++ )
		{
			Str( w, metadata.Features[i] );
			w.Write( metadata.Minimum[i] );
			w.Write( metadata.Maximum[i] );
		}
		List( w, metadata.Attributes, attributes => List( w, attributes.OrderBy( a => a.Key, StringComparer.Ordinal ).ToArray(), a => { Str( w, a.Key ); w.Write( a.Value ); } ) );
	}

	static SurfaceMaterialMetadata Metadata( BinaryReader r )
	{
		if ( !r.ReadBoolean() ) return null;
		var rules = List( r, 4, () => new FeatureRules( List( r, 9, () => new FeatureRules.Rule( Str( r ), r.ReadInt32(), List( r, 5, () => (Str( r ), r.ReadInt32()) ), null ) ) ) );
		var features = new string[Count( r, 9 )];
		var minimum = new int[features.Length];
		var maximum = new int[features.Length];
		long combinations = 1;
		for ( var i = 0; i < features.Length; i++ )
		{
			features[i] = Str( r ); minimum[i] = r.ReadInt32(); maximum[i] = r.ReadInt32();
			if ( string.IsNullOrEmpty( features[i] ) || minimum[i] > maximum[i] ) throw new InvalidDataException( "Invalid surface attribute feature." );
			combinations = checked(combinations * ((long)maximum[i] - minimum[i] + 1));
		}
		var attributes = List( r, 4, () => (IReadOnlyDictionary<string, bool>)List( r, 2, () => (Name: Str( r ), Value: r.ReadBoolean()) ).ToDictionary( a => a.Name, a => a.Value, StringComparer.OrdinalIgnoreCase ) );
		if ( rules is null || attributes is null || combinations != attributes.Length ) throw new InvalidDataException( "Invalid surface attribute table." );
		return new SurfaceMaterialMetadata { Rules = rules, Features = features, Minimum = minimum, Maximum = maximum, Attributes = attributes };
	}

	internal static void Annotations( BinaryWriter w, Annotations a )
	{
		w.Write( a is not null );
		if ( a is null ) return;
		Str( w, a.Attribute );
		Floats( w, a.Default );
		w.Write( a.SrgbRead );
		Str( w, a.Filter );
		Str( w, a.AddressU );
		Str( w, a.AddressV );
		Str( w, a.AddressW );
		w.Write( a.MaxAniso );
		Str( w, a.Comparison );
		w.Write( a.Specialized );
		Str( w, a.Source );
		Str( w, a.SourceArg );
	}

	static Annotations Annotations( BinaryReader r )
	{
		if ( !r.ReadBoolean() ) return null;
		return new Annotations
		{
			Attribute = Str( r ),
			Default = Floats( r ),
			SrgbRead = r.ReadBoolean(),
			Filter = Str( r ),
			AddressU = Str( r ),
			AddressV = Str( r ),
			AddressW = Str( r ),
			MaxAniso = r.ReadInt32(),
			Comparison = Str( r ),
			Specialized = r.ReadBoolean(),
			Source = Str( r ),
			SourceArg = Str( r ),
		};
	}

	static void List<T>( BinaryWriter w, IReadOnlyList<T> items, Action<T> write )
	{
		w.Write( items is null ? -1 : items.Count );
		foreach ( var item in items ?? [] ) write( item );
	}

	/// <summary>A list <see cref="List{T}(BinaryWriter, IReadOnlyList{T}, Action{T})"/> wrote, each item at least <paramref name="smallest"/> bytes.</summary>
	static T[] List<T>( BinaryReader r, int smallest, Func<T> read )
	{
		var count = Count( r, smallest, nullable: true );
		if ( count < 0 ) return null;
		var items = new T[count];
		for ( int i = 0; i < count; i++ ) items[i] = read();
		return items;
	}

	static void Floats( BinaryWriter w, float[] values )
	{
		w.Write( values is null ? -1 : values.Length );
		foreach ( var v in values ?? [] ) w.Write( v );
	}

	static float[] Floats( BinaryReader r )
	{
		var count = Count( r, 4, nullable: true );
		if ( count < 0 ) return null;
		var values = new float[count];
		for ( int i = 0; i < count; i++ ) values[i] = r.ReadSingle();
		return values;
	}

	static void OptionalFloat( BinaryWriter w, float? value )
	{
		w.Write( value.HasValue );
		if ( value is { } v ) w.Write( v );
	}

	static float? OptionalFloat( BinaryReader r ) => r.ReadBoolean() ? r.ReadSingle() : null;

	static void Str( BinaryWriter w, string text )
	{
		w.Write( text is not null );
		if ( text is not null ) w.Write( text );
	}

	static string Str( BinaryReader r ) => r.ReadBoolean() ? r.ReadString() : null;

	/// <summary>
	/// The most a payload inflates to. Entries come from files anyone can make: one that inflates past this, or gives a count or
	/// length past what's left of it, is corrupt (<see cref="InvalidDataException"/>, which a cache read takes as a miss) before
	/// anything is made that size.
	/// </summary>
	internal const int MaxPayloadBytes = 64 << 20;

	/// <summary>The fewest bytes <see cref="Stage(BinaryWriter, CompiledStage, Func{byte[], int})"/> writes: kind, entry, SPIR-V length, then empty lists and no globals.</summary>
	const int SmallestStage = 19;

	/// <summary>A reader over <paramref name="reader"/>'s stream that stops at <see cref="MaxPayloadBytes"/>; disposing it leaves the stream open.</summary>
	static BinaryReader Bounded( BinaryReader reader ) => new( new Budget( reader.BaseStream ), System.Text.Encoding.UTF8, leaveOpen: true );

	/// <summary>
	/// A count of items each written in at least <paramref name="smallest"/> bytes, checked against what's left of the payload;
	/// -1 (a null list) when <paramref name="nullable"/>.
	/// </summary>
	static int Count( BinaryReader r, int smallest, bool nullable = false )
	{
		var count = r.ReadInt32();
		if ( nullable && count == -1 ) return -1;
		var left = r.BaseStream is Budget budget ? budget.Left : MaxPayloadBytes;
		if ( count < 0 || (long)count * smallest > left ) throw new InvalidDataException( $"A count of {count} runs past the shader cache entry" );
		return count;
	}

	/// <summary>A read-only stream that takes at most <see cref="MaxPayloadBytes"/> from another.</summary>
	sealed class Budget( Stream inner ) : Stream
	{
		long left = MaxPayloadBytes;

		/// <summary>Bytes it may still give.</summary>
		public long Left => left;

		public override int Read( byte[] buffer, int offset, int count ) => Read( buffer.AsSpan( offset, count ) );

		public override int Read( Span<byte> buffer )
		{
			if ( buffer.IsEmpty ) return 0;
			if ( left == 0 ) throw new InvalidDataException( "The shader cache entry inflates past its budget" );
			var got = inner.Read( buffer[..(int)Math.Min( buffer.Length, left )] );
			left -= got;
			return got;
		}

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();
	}
}
