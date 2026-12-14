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
/// A versioned runtime projection appended to an SLGC archive. The original compiler payload is retained unchanged;
/// the runtime reads only ready stages and never consults source, compiler versions, or a writable shader cache.
/// </summary>
public static class PrecompiledShaderArchive
{
	/// <summary>The binary projection format version.</summary>
	public const int Version = 1;
	const ulong Magic = 0x31544E5253485242; // BRSHRNT1, little endian.
	const int FooterSize = 52;

	/// <summary>Whether a file carries a runtime projection. This does not validate its version or integrity.</summary>
	public static bool HasProjection( string path )
	{
		if ( !File.Exists( path ) ) return false;
		using var file = File.OpenRead( path );
		if ( file.Length < FooterSize ) return false;
		file.Position = file.Length - FooterSize + 12;
		Span<byte> magic = stackalloc byte[8];
		file.ReadExactly( magic );
		return BinaryPrimitives.ReadUInt64LittleEndian( magic ) == Magic;
	}

	/// <summary>Read a shader's runtime projection from its compiled archive.</summary>
	public static RuntimeShader Load( string path ) => Read( File.ReadAllBytes( path ), path );

	/// <summary>Read and validate a runtime projection, including its content digest and Source 2 shader ABI.</summary>
	public static RuntimeShader Read( byte[] archive, string name = null )
	{
		try
		{
			var (offset, length) = Projection( archive );
			using var stream = new MemoryStream( archive, offset, length, false );
			using var reader = new BinaryReader( stream, Encoding.UTF8 );
			if ( reader.ReadInt32() != ShaderFile.AbiVersion ) throw new InvalidDataException( "Shader ABI is incompatible." );
			var blobs = Array( reader, Bytes );
			var stages = Array( reader, r => ReadStage( r, blobs ) );
			var result = new RuntimeShader
			{
				Name = String( reader ),
				Modes = Array( reader, r => new ShaderMode { Name = String( r ), Fallback = String( r ), Settings = Array( r, x => (String( x ), x.ReadInt32()) ) } ),
				Features = Array( reader, ReadCombo ),
				BindingNames = Array( reader, String ),
				BoolAttributes = Array( reader, r => (Name: String( r ), Value: r.ReadBoolean()) ).ToDictionary( x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase ),
				Programs = Array( reader, r => new RuntimeProgram
				{
					Type = (ShaderProgramType)r.ReadInt32(),
					StaticCombos = Array( r, ReadCombo ),
					DynamicCombos = Array( r, ReadCombo ),
					LookupCombos = Array( r, x => new RuntimeLookupCombo { Name = String( x ), Min = x.ReadInt32(), Max = x.ReadInt32(), Static = x.ReadBoolean(), Feature = String( x ) } ),
					Variants = Array( r, x => new RuntimeVariant
					{
						Values = Array( x, y => y.ReadInt32() ),
						Stage = StageAt( stages, x.ReadInt32() ),
						Specializations = Array( x, y => new RuntimeSpecialization( String( y ), y.ReadUInt32(), y.ReadInt32() ) )
					} )
				} )
			};
			if ( stream.Position != stream.Length ) throw new InvalidDataException( "Unexpected data after runtime projection." );
			Validate( result );
			return result;
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException or IndexOutOfRangeException or NullReferenceException )
		{
			throw new InvalidDataException( $"Precompiled shader '{name ?? "<memory>"}' is missing or incompatible: {ex.Message} Rebuild the shader archive with the current shader tools.", ex );
		}
	}

	/// <summary>Append or replace a projection, keeping the SLGC compiler payload intact. Callers publish the result atomically.</summary>
	public static byte[] Write( byte[] original, RuntimeShader shader )
	{
		Validate( shader );
		var originalLength = original.Length;
		if ( originalLength >= FooterSize && BinaryPrimitives.ReadUInt64LittleEndian( original.AsSpan( originalLength - FooterSize + 12 ) ) == Magic )
			originalLength = Projection( original, checkVersion: false ).Offset;
		var blobs = new List<byte[]>();
		var blobIndices = new Dictionary<string, int>( StringComparer.Ordinal );
		var blobReferences = new Dictionary<byte[], int>( ReferenceEqualityComparer.Instance );
		int Blob( byte[] bytes )
		{
			if ( bytes is null ) return -1;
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

		using var output = new MemoryStream();
		output.Write( original, 0, originalLength );
		using var w = new BinaryWriter( output, Encoding.UTF8, true );
		w.Write( ShaderFile.AbiVersion );
		Array( w, blobs, Bytes );
		w.Write( stages.Count );
		foreach ( var stage in stages ) w.Write( stage );
		String( w, shader.Name );
		Array( w, shader.Modes, (r, m) => { String( r, m.Name ); String( r, m.Fallback ); Array( r, m.Settings, (x, s) => { String( x, s.Combo ); x.Write( s.Value ); } ); } );
		Array( w, shader.Features, WriteCombo );
		Array( w, shader.BindingNames, String );
		Array( w, shader.BoolAttributes.OrderBy( x => x.Key, StringComparer.Ordinal ).ToArray(), (r, a) => { String( r, a.Key ); r.Write( a.Value ); } );
		Array( w, shader.Programs, (r, p) =>
		{
			r.Write( (int)p.Type );
			Array( r, p.StaticCombos, WriteCombo );
			Array( r, p.DynamicCombos, WriteCombo );
			Array( r, p.LookupCombos, (x, c) => { String( x, c.Name ); x.Write( c.Min ); x.Write( c.Max ); x.Write( c.Static ); String( x, c.Feature ); } );
			Array( r, p.Variants, (x, v) =>
			{
				Array( x, v.Values, (y, value) => y.Write( value ) );
				x.Write( variants[v] );
				Array( x, v.Specializations, (y, s) => { String( y, s.Name ); y.Write( s.Id ); y.Write( s.Default ); } );
			} );
		} );
		var payloadLength = output.Length - originalLength;
		var digest = SHA256.HashData( output.GetBuffer().AsSpan( 0, checked((int)output.Length) ) );
		w.Write( payloadLength );
		w.Write( Version );
		w.Write( Magic );
		w.Write( digest );
		return output.ToArray();
	}

	static (int Offset, int Length) Projection( byte[] archive, bool checkVersion = true )
	{
		if ( archive.Length < FooterSize ) throw new InvalidDataException( "Runtime projection is absent." );
		var footer = archive.AsSpan( archive.Length - FooterSize );
		if ( BinaryPrimitives.ReadUInt64LittleEndian( footer[12..] ) != Magic ) throw new InvalidDataException( "Runtime projection is absent." );
		if ( checkVersion && BinaryPrimitives.ReadInt32LittleEndian( footer[8..] ) != Version ) throw new InvalidDataException( "Runtime projection version is incompatible." );
		var length = BinaryPrimitives.ReadInt64LittleEndian( footer );
		if ( length <= 0 || length > archive.Length - FooterSize ) throw new InvalidDataException( "Runtime projection length is invalid." );
		var digest = SHA256.HashData( archive.AsSpan( 0, archive.Length - FooterSize ) );
		if ( !CryptographicOperations.FixedTimeEquals( digest, footer[20..] ) ) throw new InvalidDataException( "Shader archive integrity check failed." );
		return (archive.Length - FooterSize - (int)length, (int)length);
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
			var keys = new HashSet<string>( StringComparer.Ordinal );
			foreach ( var variant in program.Variants )
			{
				if ( variant?.Values is null || variant.Specializations is null || variant.Values.Length != program.LookupCombos.Length || !keys.Add( string.Join( ',', variant.Values ) ) ) throw new InvalidDataException( "Invalid or duplicate variant key." );
				for ( int i = 0; i < variant.Values.Length; i++ )
					if ( variant.Values[i] < program.LookupCombos[i].Min || variant.Values[i] > program.LookupCombos[i].Max ) throw new InvalidDataException( "Variant key is out of range." );
				if ( variant.Stage is { } stage )
				{
					if ( stage.Type != program.Type ) throw new InvalidDataException( "Variant stage does not match its program." );
					if ( stage.AttributeMap is null || stage.Constants is null || stage.Resources is null || stage.GlobalMembers is null || stage.ConstantBuffers is null || stage.RenderStates is null || stage.RecordTextures is null )
						throw new InvalidDataException( "Executable stage tables are missing." );
					if ( stage.Spirv is { } spirv && (spirv.Length < 20 || spirv.Length % 4 != 0 || BinaryPrimitives.ReadUInt32LittleEndian( spirv ) != 0x07230203) )
						throw new InvalidDataException( "Invalid SPIR-V module." );
				}
				var slots = new HashSet<uint>();
				foreach ( var spec in variant.Specializations ) if ( string.IsNullOrEmpty( spec.Name ) || !slots.Add( spec.Id ) ) throw new InvalidDataException( "Invalid specialization slot." );
			}
		}
	}

	static ModuleStage StageAt( ModuleStage[] stages, int index ) => index == -1 ? null : (uint)index < (uint)stages.Length ? stages[index] : throw new InvalidDataException( "Invalid stage index." );
	static byte[] BlobAt( byte[][] blobs, int index ) => index == -1 ? null : (uint)index < (uint)blobs.Length ? blobs[index] : throw new InvalidDataException( "Invalid SPIR-V blob index." );

	static void WriteStage( BinaryWriter w, ModuleStage s, Func<byte[], int> blob )
	{
		w.Write( (int)s.Type ); String( w, s.Name ); w.Write( blob( s.Spirv ) ); Bytes( w, s.AttributeMap );
		w.Write( s.ThreadGroupSize.X ); w.Write( s.ThreadGroupSize.Y ); w.Write( s.ThreadGroupSize.Z );
		Array( w, s.Constants, WriteConstant ); Array( w, s.GenericConstants, WriteConstant );
		Array( w, s.Resources, (r, v) => { r.Write( v.Set ); r.Write( v.Binding ); WriteVariable( r, v.Variable ); r.Write( v.Sampler.HasValue ); if ( v.Sampler is { } sampler ) WriteSampler( r, sampler ); String( r, v.CounterOf ); } );
		w.Write( s.Globals.Set ); w.Write( s.Globals.Binding ); w.Write( s.Globals.Size );
		Array( w, s.GlobalMembers, WriteMember );
		Array( w, s.ConstantBuffers, (r, c) => { String( r, c.Name ); r.Write( c.Size ); Array( r, c.Members, (x, m) => { String( x, m.Name ); x.Write( m.Offset ); x.Write( m.Columns ); x.Write( m.Rows ); x.Write( m.ArraySize ); } ); } );
		Array( w, s.RenderStates, (r, v) => { r.Write( v.State ); WriteVariable( r, v.Variable ); } );
		w.Write( (int)s.Expansion.From ); w.Write( s.Expansion.Vertices ); w.Write( (int)s.Expansion.Topology ); w.Write( s.GpuDriven );
		Array( w, s.RecordTextures, WriteMember );
	}

	static ModuleStage ReadStage( BinaryReader r, byte[][] blobs ) => new()
	{
		Type = (ShaderProgramType)r.ReadInt32(), Name = String( r ), Spirv = BlobAt( blobs, r.ReadInt32() ), AttributeMap = Bytes( r ),
		ThreadGroupSize = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32()), Constants = Array( r, ReadConstant ), GenericConstants = Array( r, ReadConstant ),
		Resources = Array( r, x => new ModuleResource( x.ReadInt32(), x.ReadInt32(), ReadVariable( x ), x.ReadBoolean() ? ReadSampler( x ) : null, String( x ) ) ),
		Globals = (r.ReadInt32(), r.ReadInt32(), r.ReadInt32()), GlobalMembers = Array( r, ReadMember ),
		ConstantBuffers = Array( r, x => new ConstantBufferLayout { Name = String( x ), Size = x.ReadInt32(), Members = Array( x, y => (String( y ), y.ReadInt32(), y.ReadInt32(), y.ReadInt32(), y.ReadInt32()) ) } ),
		RenderStates = Array( r, x => (x.ReadInt32(), ReadVariable( x )) ),
		Expansion = new PrimitiveExpansion( (ExpandedPrimitive)r.ReadInt32(), r.ReadInt32(), (PrimitiveTopology)r.ReadInt32() ), GpuDriven = r.ReadBoolean(),
		RecordTextures = Array( r, ReadMember )
	};

	static void WriteMember( BinaryWriter w, (ShaderVariable Variable, int Offset) m ) { WriteVariable( w, m.Variable ); w.Write( m.Offset ); }
	static (ShaderVariable, int) ReadMember( BinaryReader r ) => (ReadVariable( r ), r.ReadInt32());
	static void WriteConstant( BinaryWriter w, SpecializationConstant c ) { w.Write( c.Id ); w.Write( c.Value ); }
	static SpecializationConstant ReadConstant( BinaryReader r ) => new( r.ReadUInt32(), r.ReadUInt32() );

	static void WriteCombo( BinaryWriter w, ShaderCombo c )
	{
		String( w, c.Name ); String( w, c.Group ); w.Write( c.Specialization ); w.Write( c.Min ); w.Write( c.Max ); w.Write( c.Source ); w.Write( c.FeatureIndex ); Array( w, c.Strings, String );
	}
	static ShaderCombo ReadCombo( BinaryReader r ) => new() { Name = String( r ), Group = String( r ), Specialization = r.ReadBoolean(), Min = r.ReadInt32(), Max = r.ReadInt32(), Source = r.ReadInt32(), FeatureIndex = r.ReadInt32(), Strings = Array( r, String ) };

	static void WriteVariable( BinaryWriter w, ShaderVariable v )
	{
		w.Write( v is not null ); if ( v is null ) return;
		String( w, v.Name ); String( w, v.Attribute ); w.Write( (int)v.Source ); w.Write( v.SourceIndex ); w.Write( (int)v.Type ); w.Write( (int)v.Register );
		w.Write( v.RegisterElements ); w.Write( v.RenderStateId ); String( w, v.DefaultTexture );
		Array( w, v.IntDefault, (x, y) => x.Write( y ) ); Array( w, v.FloatDefault, (x, y) => x.Write( y ) );
		String( w, v.UiGroup ); w.Write( v.UiType ); w.Write( v.UiStep );
		Array( w, v.IntMin, (x, y) => x.Write( y ) ); Array( w, v.IntMax, (x, y) => x.Write( y ) );
		Array( w, v.FloatMin, (x, y) => x.Write( y ) ); Array( w, v.FloatMax, (x, y) => x.Write( y ) );
		String( w, v.TextureEnding ); Bytes( w, v.Expression );
	}
	static ShaderVariable ReadVariable( BinaryReader r ) => !r.ReadBoolean() ? null : new()
	{
		Name = String( r ), Attribute = String( r ), Source = (VariableSource)r.ReadInt32(), SourceIndex = r.ReadInt32(), Type = (VariableType)r.ReadInt32(), Register = (RegisterType)r.ReadInt32(),
		RegisterElements = r.ReadInt32(), RenderStateId = r.ReadInt32(), DefaultTexture = String( r ),
		IntDefault = Array( r, x => x.ReadInt32() ), FloatDefault = Array( r, x => x.ReadSingle() ), UiGroup = String( r ), UiType = r.ReadInt32(), UiStep = r.ReadSingle(),
		IntMin = Array( r, x => x.ReadInt32() ), IntMax = Array( r, x => x.ReadInt32() ), FloatMin = Array( r, x => x.ReadSingle() ), FloatMax = Array( r, x => x.ReadSingle() ),
		TextureEnding = String( r ), Expression = Bytes( r )
	};

	static void WriteSampler( BinaryWriter w, SamplerInfo s )
	{
		w.Write( (int)s.MinFilter ); w.Write( (int)s.MagFilter ); w.Write( (int)s.MipFilter ); w.Write( (int)s.AddressU ); w.Write( (int)s.AddressV ); w.Write( (int)s.AddressW );
		w.Write( s.MaxAnisotropy ); w.Write( (int)s.Compare ); w.Write( s.MinLod ); w.Write( s.MaxLod ); w.Write( s.MipBias ); w.Write( s.FixedMipBias );
	}
	static SamplerInfo ReadSampler( BinaryReader r ) => new()
	{
		MinFilter = (Filter)r.ReadInt32(), MagFilter = (Filter)r.ReadInt32(), MipFilter = (Filter)r.ReadInt32(), AddressU = (AddressMode)r.ReadInt32(), AddressV = (AddressMode)r.ReadInt32(), AddressW = (AddressMode)r.ReadInt32(),
		MaxAnisotropy = r.ReadSingle(), Compare = (CompareFunction)r.ReadInt32(), MinLod = r.ReadSingle(), MaxLod = r.ReadSingle(), MipBias = r.ReadSingle(), FixedMipBias = r.ReadBoolean()
	};

	static void String( BinaryWriter w, string value ) => Bytes( w, value is null ? null : Encoding.UTF8.GetBytes( value ) );
	static string String( BinaryReader r ) { var bytes = Bytes( r ); return bytes is null ? null : Encoding.UTF8.GetString( bytes ); }
	static void Bytes( BinaryWriter w, byte[] value ) { w.Write( value?.Length ?? -1 ); if ( value is not null ) w.Write( value ); }
	static byte[] Bytes( BinaryReader r ) { var count = Count( r ); return count == -1 ? null : r.ReadBytes( count ); }
	static void Array<T>( BinaryWriter w, IReadOnlyCollection<T> values, Action<BinaryWriter, T> write )
	{
		w.Write( values?.Count ?? -1 ); if ( values is not null ) foreach ( var value in values ) write( w, value );
	}
	static T[] Array<T>( BinaryReader r, Func<BinaryReader, T> read )
	{
		var count = Count( r ); if ( count == -1 ) return null;
		var values = new T[count]; for ( int i = 0; i < count; i++ ) values[i] = read( r ); return values;
	}
	static int Count( BinaryReader r )
	{
		var count = r.ReadInt32();
		if ( count < -1 || count > r.BaseStream.Length - r.BaseStream.Position ) throw new InvalidDataException( "Invalid table length." );
		return count;
	}
}
