using Borealis.Shaders;
using Borealis.Vulkan;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Borealis.ShaderRuntime;

/// <summary>
/// The cooked shader format shared by desktop drawing and the scene renderer. SPIR-V blobs are stored once;
/// all binding, variant and material data is ready to consume without shader source or compiler libraries.
/// </summary>
public static class PrecompiledShaderArchive
{
	/// <summary>The SLGC runtime format version, independent of its stable source envelope.</summary>
	public const int Version = 9;
	const uint Magic = 0x43474C53; // SLGC, little endian.
								   // Preserve the version-7 source envelope independently of the runtime layout. Future runtime versions
								   // keep this prefix so older tools can recover source without understanding the executable tables.
	internal const uint SourceDigestTag = 0x48535253; // SRSH

	/// <summary>Whether a file is a cooked Slang shader. Reading validates its version and integrity.</summary>
	public static bool IsCompiled( string path )
	{
		if ( !File.Exists( path ) ) return false;
		using var file = File.OpenRead( path );
		if ( file.Length < 4 ) return false;
		Span<byte> magic = stackalloc byte[4];
		file.ReadExactly( magic );
		return BinaryPrimitives.ReadUInt32LittleEndian( magic ) == Magic;
	}

	/// <summary>Read a cooked shader without reading its embedded source envelope.</summary>
	public static RuntimeShader Load( string path ) => Load( path, out _ );

	internal static RuntimeShader Load( string path, out string identity )
	{
		// The payload streams through the reader's window, so the file needs no buffer of its own.
		using var stream = new FileStream( path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan );
		return Read( stream, path, out identity );
	}

	/// <summary>Read and validate the executable data. Embedded source is reserved for explicit recovery.</summary>
	public static RuntimeShader Read( byte[] archive, string name = null )
	{
		try
		{
			using var stream = new MemoryStream( archive, writable: false );
			var (length, digest) = Header( stream, name );
			// Hash and read the payload where it lies: everything read is copied out, nothing keeps the caller's array.
			var offset = (int)stream.Position;
			if ( !CryptographicOperations.FixedTimeEquals( SHA256.HashData( archive.AsSpan( offset, length ) ), digest ) ) throw new InvalidDataException( "Shader archive integrity check failed." );
			using var reader = ArchiveReader.FromMemory( archive, offset, length );
			return Payload( reader, name );
		}
		catch ( Exception ex ) when ( IsCorrupt( ex ) )
		{
			throw Incompatible( name, ex );
		}
	}

	/// <summary>Read executable data from a seekable stream, skipping the source envelope. Leaves the stream open.</summary>
	public static RuntimeShader Read( Stream archive, string name = null ) => Read( archive, name, out _ );

	static RuntimeShader Read( Stream archive, string name, out string identity )
	{
		identity = null;
		try
		{
			var (length, digest) = Header( archive, name );
			// The payload is hashed as it is read. Nothing read escapes unless the whole payload then matches its digest, and a
			// payload that fails to parse is still hashed to the end, so corruption is reported as such, ahead of its symptoms.
			using var reader = ArchiveReader.FromStream( archive, length );
			RuntimeShader result;
			try
			{
				result = Payload( reader, name );
			}
			catch ( Exception ) when ( !reader.HashMatches( digest ) )
			{
				throw new InvalidDataException( "Shader archive integrity check failed." );
			}
			if ( !reader.HashMatches( digest ) ) throw new InvalidDataException( "Shader archive integrity check failed." );
			identity = Convert.ToHexString( digest );
			return result;
		}
		catch ( Exception ex ) when ( IsCorrupt( ex ) )
		{
			throw Incompatible( name, ex );
		}
	}

	static bool IsCorrupt( Exception ex ) => ex is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException or IndexOutOfRangeException;

	static InvalidDataException Incompatible( string name, Exception ex ) =>
		new( $"Precompiled shader '{name ?? "<memory>"}' is missing or incompatible: {ex.Message} Rebuild the shader archive with the current shader tools.", ex );

	/// <summary>Checks the header, skips the source envelope and returns the runtime payload's length and digest; the stream is left at the payload.</summary>
	static (int Length, byte[] Digest) Header( Stream archive, string name )
	{
		using var header = new BinaryReader( archive, Encoding.UTF8, leaveOpen: true );
		if ( archive.Length < 16 || header.ReadUInt32() != Magic ) throw new InvalidDataException( "Cooked shader header is absent." );
		var format = header.ReadInt32();
		if ( format != Version ) throw new ShaderVersionException( name, "format version", format, Version ) { ArchiveVersion = format };
		header.ReadInt32(); // Source API level: only recovery tools interpret it.
		var sourceLength = header.ReadInt32();
		if ( sourceLength < 4 || sourceLength > archive.Length - archive.Position - 40 ) throw new InvalidDataException( "Source envelope length is invalid." );
		archive.Seek( sourceLength, SeekOrigin.Current );
		var length = header.ReadInt64();
		var digest = header.ReadBytes( 32 );
		if ( length <= 0 || length > int.MaxValue || length != archive.Length - archive.Position ) throw new InvalidDataException( "Cooked shader length is invalid." );
		return ((int)length, digest);
	}

	// Record tables shared within a payload by their bytes (ArchiveReader.Shared).
	const int SharedVariables = 0, SharedAttributeMaps = 1, SharedConstants = 2, SharedResources = 3, SharedMembers = 4, SharedConstantBuffers = 5, SharedRenderStates = 6, SharedSpecializations = 7;

	static RuntimeShader Payload( ArchiveReader reader, string name )
	{
		var abi = reader.ReadInt32();
		if ( ShaderFile.Compatibility( abi ) != ShaderLoadAction.Load ) throw new ShaderVersionException( name, "ABI", abi, ShaderFile.AbiVersion );
		var blobs = Array( reader, r => { var bytes = r.Bytes(); ValidateSpirv( bytes ); return bytes; } );
		var stages = Array( reader, r => ReadStage( r, blobs ) );
		var result = new RuntimeShader
		{
			Name = reader.String(),
			UsesStandardSurface = reader.ReadBoolean(),
			GpuDrivenReadsDrawIds = reader.ReadBoolean(),
			Modes = Array( reader, r => new ShaderMode { Name = r.String(), Fallback = r.String(), Settings = Array( r, x => (x.String(), x.ReadInt32()) ) } ),
			Features = Array( reader, ReadCombo ),
			BindingNames = Array( reader, r => r.String() ),
			BoolAttributes = Array( reader, r => (Name: r.String(), Value: r.ReadBoolean()) ).ToDictionary( x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase ),
			Programs = Array( reader, r => new RuntimeProgram
			{
				Type = (ShaderProgramType)r.ReadInt32(),
				StaticCombos = Array( r, ReadCombo ),
				DynamicCombos = Array( r, ReadCombo ),
				LookupCombos = Array( r, x => new RuntimeLookupCombo { Name = x.String(), Min = x.ReadInt32(), Max = x.ReadInt32(), Static = x.ReadBoolean(), Feature = x.String() } ),
				Variants = Array( r, x => new RuntimeVariant
				{
					Values = Array( x, y => y.ReadInt32() ),
					Unavailable = x.ReadBoolean(),
					Stage = StageAt( stages, x.ReadInt32() ),
					Specializations = x.Shared( SharedSpecializations, y => SkipTable( y, SkipSpecializations ), y => Array( y, z => new RuntimeSpecialization( z.String(), z.ReadUInt32(), z.ReadInt32() ) ) )
				} )
			} ),
			Surface = reader.ReadBoolean() ? Surface( reader, blobs, name ) : null
		};
		if ( reader.Remaining != 0 ) throw new InvalidDataException( "Unexpected data after shader tables." );
		Validate( result );
		return result;
	}

	static Borealis.Slang.CompiledShader Surface( ArchiveReader reader, byte[][] blobs, string name )
	{
		using var nested = new BinaryReader( reader, Encoding.UTF8, leaveOpen: true );
		return SurfaceShaderBinary.Read( nested, blobs, name );
	}

	/// <summary>Write a complete cooked shader. Callers publish the result atomically.</summary>
	public static byte[] Write( RuntimeShader shader, ShaderSourceBundle sources = null )
	{
		Validate( shader );
		var blobs = new List<byte[]>();
		var blobIndices = new Dictionary<string, int>( StringComparer.Ordinal );
		var blobReferences = new Dictionary<byte[], int>( ReferenceEqualityComparer.Instance );
		int Blob( byte[] bytes )
		{
			if ( bytes is null ) return -1;
			ValidateSpirv( bytes );
			if ( blobReferences.TryGetValue( bytes, out var known ) ) return known;
			var key = Convert.ToHexString( SHA256.HashData( bytes ) );
			if ( blobIndices.TryGetValue( key, out var index ) ) { blobReferences.Add( bytes, index ); return index; }
			blobIndices.Add( key, index = blobs.Count );
			blobReferences.Add( bytes, index );
			blobs.Add( bytes );
			return index;
		}

		var stages = new List<byte[]>();
		var stageIndices = new Dictionary<string, int>( StringComparer.Ordinal );
		var stageReferences = new Dictionary<ModuleStage, int>( ReferenceEqualityComparer.Instance );
		var variants = new Dictionary<RuntimeVariant, int>();
		using var stageStream = new MemoryStream();
		using var stageWriter = new BinaryWriter( stageStream, Encoding.UTF8, true );
		foreach ( var variant in shader.Programs.SelectMany( p => p.Variants ) )
		{
			if ( variant.Stage is null ) { variants[variant] = -1; continue; }
			if ( stageReferences.TryGetValue( variant.Stage, out var known ) ) { variants[variant] = known; continue; }
			stageStream.SetLength( 0 );
			WriteStage( stageWriter, variant.Stage, Blob );
			var bytes = stageStream.GetBuffer().AsSpan( 0, checked((int)stageStream.Length) );
			var key = Convert.ToHexString( SHA256.HashData( bytes ) );
			if ( !stageIndices.TryGetValue( key, out var index ) )
			{
				stageIndices.Add( key, index = stages.Count );
				stages.Add( bytes.ToArray() );
			}
			stageReferences.Add( variant.Stage, index );
			variants[variant] = index;
		}

		using var surfaceStream = new MemoryStream();
		using ( var surfaceWriter = new BinaryWriter( surfaceStream, Encoding.UTF8, true ) )
		{
			surfaceWriter.Write( shader.Surface is not null );
			if ( shader.Surface is not null ) SurfaceShaderBinary.Write( surfaceWriter, shader.Surface, Blob );
		}
		using var envelope = new MemoryStream();
		using ( var sourceWriter = new BinaryWriter( envelope, Encoding.UTF8, leaveOpen: true ) )
		{
			sourceWriter.Write( sources?.Files.Count ?? 0 );
			foreach ( var (name, text) in sources?.Files ?? [] )
			{
				sourceWriter.Write( name );
				sourceWriter.Write( text );
			}
			var sourceDigest = SHA256.HashData( envelope.GetBuffer().AsSpan( 0, checked((int)envelope.Length) ) );
			sourceWriter.Write( SourceDigestTag );
			sourceWriter.Write( sourceDigest );
		}
		using var output = new MemoryStream();
		using var w = new BinaryWriter( output, Encoding.UTF8, true );
		w.Write( Magic );
		w.Write( Version );
		w.Write( sources?.ApiLevel ?? 0 );
		w.Write( checked((int)envelope.Length) );
		w.Write( envelope.GetBuffer().AsSpan( 0, checked((int)envelope.Length) ) );
		var runtimeHeader = output.Position;
		w.Write( 0L );
		w.Write( new byte[32] );
		var payloadStart = output.Position;
		w.Write( ShaderFile.AbiVersion );
		Array( w, blobs, Bytes );
		w.Write( stages.Count );
		foreach ( var stage in stages ) w.Write( stage );
		String( w, shader.Name );
		w.Write( shader.UsesStandardSurface );
		w.Write( shader.GpuDrivenReadsDrawIds );
		Array( w, shader.Modes, ( r, m ) => { String( r, m.Name ); String( r, m.Fallback ); Array( r, m.Settings, ( x, s ) => { String( x, s.Combo ); x.Write( s.Value ); } ); } );
		Array( w, shader.Features, WriteCombo );
		Array( w, shader.BindingNames, String );
		Array( w, shader.BoolAttributes.OrderBy( x => x.Key, StringComparer.Ordinal ).ToArray(), ( r, a ) => { String( r, a.Key ); r.Write( a.Value ); } );
		Array( w, shader.Programs, ( r, p ) =>
		{
			r.Write( (int)p.Type );
			Array( r, p.StaticCombos, WriteCombo );
			Array( r, p.DynamicCombos, WriteCombo );
			Array( r, p.LookupCombos, ( x, c ) => { String( x, c.Name ); x.Write( c.Min ); x.Write( c.Max ); x.Write( c.Static ); String( x, c.Feature ); } );
			Array( r, p.Variants, ( x, v ) =>
			{
				Array( x, v.Values, ( y, value ) => y.Write( value ) );
				x.Write( v.Unavailable );
				x.Write( variants[v] );
				Array( x, v.Specializations, ( y, s ) => { String( y, s.Name ); y.Write( s.Id ); y.Write( s.Default ); } );
			} );
		} );
		w.Write( surfaceStream.GetBuffer().AsSpan( 0, checked((int)surfaceStream.Length) ) );
		var payloadLength = output.Length - payloadStart;
		var digest = SHA256.HashData( output.GetBuffer().AsSpan( checked((int)payloadStart), checked((int)payloadLength) ) );
		output.Position = runtimeHeader;
		w.Write( payloadLength );
		w.Write( digest );
		return output.ToArray();
	}

	static void Validate( RuntimeShader shader )
	{
		if ( shader?.Modes is null || shader.Features is null || shader.Programs is null || shader.BindingNames is null || shader.BoolAttributes is null )
			throw new InvalidDataException( "Shader tables are missing." );
		var modeNames = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var mode in shader.Modes )
			if ( mode is null || string.IsNullOrEmpty( mode.Name ) || !modeNames.Add( mode.Name ) ) throw new InvalidDataException( "Invalid or duplicate shader mode." );
		if ( shader.BindingNames.Any( string.IsNullOrEmpty ) ) throw new InvalidDataException( "Invalid binding name." );
		var featureNames = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var feature in shader.Features )
			if ( feature is null || string.IsNullOrEmpty( feature.Name ) || feature.Min > feature.Max || !featureNames.Add( feature.Name ) ) throw new InvalidDataException( "Invalid feature declaration." );
		var types = new HashSet<ShaderProgramType>();
		foreach ( var program in shader.Programs )
		{
			if ( program is null || program.Type is not (ShaderProgramType.Vertex or ShaderProgramType.Pixel or ShaderProgramType.Compute or ShaderProgramType.Task or ShaderProgramType.Mesh) || !types.Add( program.Type ) )
				throw new InvalidDataException( "Invalid or duplicate executable stage." );
			if ( program.LookupCombos is null || program.Variants is null || program.StaticCombos is null || program.DynamicCombos is null ) throw new InvalidDataException( "Stage tables are missing." );
			var names = new HashSet<string>( StringComparer.Ordinal );
			foreach ( var combo in program.LookupCombos )
				if ( combo is null || string.IsNullOrEmpty( combo.Name ) || combo.Min > combo.Max || !names.Add( combo.Name ) || (combo.Feature is not null && !featureNames.Contains( combo.Feature )) )
					throw new InvalidDataException( "Invalid lookup input." );
			var keys = new HashSet<int[]>( ArrayKeyComparer<int>.Instance );
			foreach ( var variant in program.Variants )
			{
				if ( variant?.Values is null || variant.Specializations is null || variant.Values.Length != program.LookupCombos.Length || !keys.Add( variant.Values ) ) throw new InvalidDataException( "Invalid or duplicate variant key." );
				for ( int i = 0; i < variant.Values.Length; i++ )
					if ( variant.Values[i] < program.LookupCombos[i].Min || variant.Values[i] > program.LookupCombos[i].Max ) throw new InvalidDataException( "Variant key is out of range." );
				if ( variant.Stage is { } stage )
				{
					if ( stage.Type != program.Type ) throw new InvalidDataException( "Variant stage does not match its program." );
					if ( stage.AttributeMap is null || stage.Constants is null || stage.Resources is null || stage.GlobalMembers is null || stage.ConstantBuffers is null || stage.RenderStates is null || stage.RecordTextures is null )
						throw new InvalidDataException( "Executable stage tables are missing." );
					if ( stage.Spirv is { } spirv ) ValidateSpirv( spirv );
				}
				var slots = new HashSet<uint>();
				foreach ( var spec in variant.Specializations ) if ( string.IsNullOrEmpty( spec.Name ) || !slots.Add( spec.Id ) ) throw new InvalidDataException( "Invalid specialization slot." );
			}
		}
	}

	static void ValidateSpirv( byte[] spirv )
	{
		if ( spirv is null || spirv.Length < 20 || spirv.Length % 4 != 0 || BinaryPrimitives.ReadUInt32LittleEndian( spirv ) != 0x07230203 )
			throw new InvalidDataException( "Invalid SPIR-V module." );
	}

	static ModuleStage StageAt( ModuleStage[] stages, int index ) => index == -1 ? null : (uint)index < (uint)stages.Length ? stages[index] : throw new InvalidDataException( "Invalid stage index." );
	static byte[] BlobAt( byte[][] blobs, int index ) => index == -1 ? null : (uint)index < (uint)blobs.Length ? blobs[index] : throw new InvalidDataException( "Invalid SPIR-V blob index." );

	static void WriteStage( BinaryWriter w, ModuleStage s, Func<byte[], int> blob )
	{
		w.Write( (int)s.Type ); String( w, s.Name ); w.Write( blob( s.Spirv ) ); Bytes( w, s.AttributeMap );
		w.Write( s.ThreadGroupSize.X ); w.Write( s.ThreadGroupSize.Y ); w.Write( s.ThreadGroupSize.Z );
		Array( w, s.Constants, WriteConstant ); Array( w, s.GenericConstants, WriteConstant );
		Array( w, s.Resources, ( r, v ) => { r.Write( v.Set ); r.Write( v.Binding ); WriteVariable( r, v.Variable ); r.Write( v.Sampler.HasValue ); if ( v.Sampler is { } sampler ) WriteSampler( r, sampler ); String( r, v.CounterOf ); } );
		w.Write( s.Globals.Set ); w.Write( s.Globals.Binding ); w.Write( s.Globals.Size );
		Array( w, s.GlobalMembers, WriteMember );
		Array( w, s.ConstantBuffers, ( r, c ) => { String( r, c.Name ); r.Write( c.Size ); Array( r, c.Members, ( x, m ) => { String( x, m.Name ); x.Write( m.Offset ); x.Write( m.Columns ); x.Write( m.Rows ); x.Write( m.ArraySize ); } ); } );
		Array( w, s.RenderStates, ( r, v ) => { r.Write( v.State ); WriteVariable( r, v.Variable ); } );
		w.Write( (int)s.Expansion.From ); w.Write( s.Expansion.Vertices ); w.Write( (int)s.Expansion.Topology ); w.Write( s.GpuDriven );
		Array( w, s.RecordTextures, WriteMember );
	}

	// Stages are unique, but the tables inside them repeat across a shader's stages (one archive held 142,198 variable records
	// of which 108 differed). Each table and variable is shared by its bytes; a hit skips its parse. Every skip below mirrors
	// the read beside it, and ArchiveReader.Shared only keeps a record whose read consumed what its skip measured.
	static ModuleStage ReadStage( ArchiveReader r, byte[][] blobs ) => new()
	{
		Type = (ShaderProgramType)r.ReadInt32(),
		Name = r.String(),
		Spirv = BlobAt( blobs, r.ReadInt32() ),
		AttributeMap = r.Shared( SharedAttributeMaps, x => x.SkipBytes(), x => x.Bytes() ),
		ThreadGroupSize = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32()),
		Constants = ReadConstants( r ),
		GenericConstants = ReadConstants( r ),
		Resources = r.Shared( SharedResources, x => SkipTable( x, SkipResource ), x => Array( x, y => new ModuleResource( y.ReadInt32(), y.ReadInt32(), ReadVariable( y ), y.ReadBoolean() ? ReadSampler( y ) : null, y.String() ) ) ),
		Globals = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32()),
		GlobalMembers = ReadMembers( r ),
		ConstantBuffers = r.Shared( SharedConstantBuffers, x => SkipTable( x, SkipConstantBuffer ), x => Array( x, y => new ConstantBufferLayout { Name = y.String(), Size = y.ReadInt32(), Members = Array( y, z => (z.String(), z.ReadInt32(), z.ReadInt32(), z.ReadInt32(), z.ReadInt32()) ) } ) ),
		RenderStates = r.Shared( SharedRenderStates, x => SkipTable( x, SkipRenderState ), x => Array( x, y => (y.ReadInt32(), ReadVariable( y )) ) ),
		Expansion = new PrimitiveExpansion( (ExpandedPrimitive)r.ReadInt32(), r.ReadInt32(), (PrimitiveTopology)r.ReadInt32() ),
		GpuDriven = r.ReadBoolean(),
		RecordTextures = ReadMembers( r )
	};

	static SpecializationConstant[] ReadConstants( ArchiveReader r ) => r.Shared( SharedConstants, x => x.SkipFixed( 8 ), x => Array( x, ReadConstant ) );
	static (ShaderVariable, int)[] ReadMembers( ArchiveReader r ) => r.Shared( SharedMembers, x => SkipTable( x, SkipMember ), x => Array( x, ReadMember ) );

	/// <summary>Skips a table of items, each skipped by <paramref name="item"/>.</summary>
	static void SkipTable( ArchiveReader r, Action<ArchiveReader> item ) { var count = r.Count(); for ( int i = 0; i < count; i++ ) item( r ); }

	static void SkipVariable( ArchiveReader r )
	{
		if ( !r.ReadBoolean() ) return;
		r.SkipBytes(); r.SkipBytes(); // Name, Attribute
		r.Skip( 6 * 4 ); // Source, SourceIndex, Type, Register, RegisterElements, RenderStateId
		r.SkipBytes(); // DefaultTexture
		r.SkipFixed( 4 ); r.SkipFixed( 4 ); // IntDefault, FloatDefault
		r.SkipBytes(); // UiGroup
		r.Skip( 2 * 4 ); // UiType, UiStep
		r.SkipFixed( 4 ); r.SkipFixed( 4 ); r.SkipFixed( 4 ); r.SkipFixed( 4 ); // IntMin, IntMax, FloatMin, FloatMax
		r.SkipBytes(); r.SkipBytes(); // TextureEnding, Expression
	}

	static void SkipMember( ArchiveReader r ) { SkipVariable( r ); r.Skip( 4 ); }
	static void SkipRenderState( ArchiveReader r ) { r.Skip( 4 ); SkipVariable( r ); }
	static void SkipResource( ArchiveReader r ) { r.Skip( 2 * 4 ); SkipVariable( r ); if ( r.ReadBoolean() ) r.Skip( SamplerBytes ); r.SkipBytes(); }
	static void SkipConstantBuffer( ArchiveReader r ) { r.SkipBytes(); r.Skip( 4 ); SkipTable( r, x => { x.SkipBytes(); x.Skip( 4 * 4 ); } ); }
	static void SkipSpecializations( ArchiveReader r ) { r.SkipBytes(); r.Skip( 2 * 4 ); }

	/// <summary>What <see cref="WriteSampler"/> writes: eleven 4-byte fields and a bool.</summary>
	const int SamplerBytes = 11 * 4 + 1;

	static void WriteMember( BinaryWriter w, (ShaderVariable Variable, int Offset) m ) { WriteVariable( w, m.Variable ); w.Write( m.Offset ); }
	static (ShaderVariable, int) ReadMember( ArchiveReader r ) => (ReadVariable( r ), r.ReadInt32());
	static void WriteConstant( BinaryWriter w, SpecializationConstant c ) { w.Write( c.Id ); w.Write( c.Value ); }
	static SpecializationConstant ReadConstant( ArchiveReader r ) => new( r.ReadUInt32(), r.ReadUInt32() );

	static void WriteCombo( BinaryWriter w, ShaderCombo c )
	{
		String( w, c.Name ); String( w, c.Group ); w.Write( c.Specialization ); w.Write( c.Min ); w.Write( c.Max ); w.Write( c.Source ); w.Write( c.FeatureIndex ); Array( w, c.Strings, String );
	}
	static ShaderCombo ReadCombo( ArchiveReader r ) => new() { Name = r.String(), Group = r.String(), Specialization = r.ReadBoolean(), Min = r.ReadInt32(), Max = r.ReadInt32(), Source = r.ReadInt32(), FeatureIndex = r.ReadInt32(), Strings = Array( r, x => x.String() ) };

	static void WriteVariable( BinaryWriter w, ShaderVariable v )
	{
		w.Write( v is not null ); if ( v is null ) return;
		String( w, v.Name ); String( w, v.Attribute ); w.Write( (int)v.Source ); w.Write( v.SourceIndex ); w.Write( (int)v.Type ); w.Write( (int)v.Register );
		w.Write( v.RegisterElements ); w.Write( v.RenderStateId ); String( w, v.DefaultTexture );
		Array( w, v.IntDefault, ( x, y ) => x.Write( y ) ); Array( w, v.FloatDefault, ( x, y ) => x.Write( y ) );
		String( w, v.UiGroup ); w.Write( v.UiType ); w.Write( v.UiStep );
		Array( w, v.IntMin, ( x, y ) => x.Write( y ) ); Array( w, v.IntMax, ( x, y ) => x.Write( y ) );
		Array( w, v.FloatMin, ( x, y ) => x.Write( y ) ); Array( w, v.FloatMax, ( x, y ) => x.Write( y ) );
		String( w, v.TextureEnding ); Bytes( w, v.Expression );
	}
	static ShaderVariable ReadVariable( ArchiveReader r ) => r.Shared( SharedVariables, SkipVariable, ReadUniqueVariable );

	static ShaderVariable ReadUniqueVariable( ArchiveReader r ) => !r.ReadBoolean() ? null : new()
	{
		Name = r.String(),
		Attribute = r.String(),
		Source = (VariableSource)r.ReadInt32(),
		SourceIndex = r.ReadInt32(),
		Type = (VariableType)r.ReadInt32(),
		Register = (RegisterType)r.ReadInt32(),
		RegisterElements = r.ReadInt32(),
		RenderStateId = r.ReadInt32(),
		DefaultTexture = r.String(),
		IntDefault = Array( r, x => x.ReadInt32() ),
		FloatDefault = Array( r, x => x.ReadSingle() ),
		UiGroup = r.String(),
		UiType = r.ReadInt32(),
		UiStep = r.ReadSingle(),
		IntMin = Array( r, x => x.ReadInt32() ),
		IntMax = Array( r, x => x.ReadInt32() ),
		FloatMin = Array( r, x => x.ReadSingle() ),
		FloatMax = Array( r, x => x.ReadSingle() ),
		TextureEnding = r.String(),
		Expression = r.Bytes()
	};

	static void WriteSampler( BinaryWriter w, SamplerInfo s )
	{
		w.Write( (int)s.MinFilter ); w.Write( (int)s.MagFilter ); w.Write( (int)s.MipFilter ); w.Write( (int)s.AddressU ); w.Write( (int)s.AddressV ); w.Write( (int)s.AddressW );
		w.Write( s.MaxAnisotropy ); w.Write( (int)s.Compare ); w.Write( s.MinLod ); w.Write( s.MaxLod ); w.Write( s.MipBias ); w.Write( s.FixedMipBias );
	}
	static SamplerInfo ReadSampler( ArchiveReader r ) => new()
	{
		MinFilter = (Filter)r.ReadInt32(),
		MagFilter = (Filter)r.ReadInt32(),
		MipFilter = (Filter)r.ReadInt32(),
		AddressU = (AddressMode)r.ReadInt32(),
		AddressV = (AddressMode)r.ReadInt32(),
		AddressW = (AddressMode)r.ReadInt32(),
		MaxAnisotropy = r.ReadSingle(),
		Compare = (CompareFunction)r.ReadInt32(),
		MinLod = r.ReadSingle(),
		MaxLod = r.ReadSingle(),
		MipBias = r.ReadSingle(),
		FixedMipBias = r.ReadBoolean()
	};

	static void String( BinaryWriter w, string value ) => Bytes( w, value is null ? null : Encoding.UTF8.GetBytes( value ) );
	static void Bytes( BinaryWriter w, byte[] value ) { w.Write( value?.Length ?? -1 ); if ( value is not null ) w.Write( value ); }
	static void Array<T>( BinaryWriter w, IReadOnlyCollection<T> values, Action<BinaryWriter, T> write )
	{
		w.Write( values?.Count ?? -1 ); if ( values is not null ) foreach ( var value in values ) write( w, value );
	}
	static T[] Array<T>( ArchiveReader r, Func<ArchiveReader, T> read )
	{
		var count = r.Count(); if ( count <= 0 ) return count == 0 ? [] : null;
		var values = new T[count]; for ( int i = 0; i < count; i++ ) values[i] = read( r ); return values;
	}
}
