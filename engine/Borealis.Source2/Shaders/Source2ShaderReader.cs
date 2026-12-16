using Borealis.Shaders;
using Borealis.Source2.Resources;
using System.IO;

namespace Borealis.Source2.Shaders;

/// <summary>Reads Source 2 compiled shader resources into shared shader descriptions.</summary>
public sealed class Source2ShaderReader : IShaderReader
{
	/// <summary>The stateless Source 2 shader reader.</summary>
	public static Source2ShaderReader Instance { get; } = new();

	ShaderFile IShaderReader.Read( byte[] data, string name, bool allowOutdated ) => ReadCore( data, name, allowOutdated );

	/// <summary>Read a shader from its Source 2 <c>.shader_c</c> bytes.</summary>
	public static ShaderFile Read( byte[] data, string name = null ) => ReadCore( data, name ?? "shader", false );

	/// <summary>Read a Source 2 <c>.shader_c</c> from disk.</summary>
	public static ShaderFile Load( string path ) => Read( File.ReadAllBytes( path ), path );

	/// <summary>Read a shader description even when its GPU layout is incompatible.</summary>
	public static ShaderFile ReadOutdated( byte[] data, string name = null ) => ReadCore( data, name ?? "shader", true );

	/// <summary>Read a shader description from disk even when its programs require recompilation.</summary>
	public static ShaderFile LoadOutdated( string path ) => ReadOutdated( File.ReadAllBytes( path ), path );

	static ShaderFile ReadCore( byte[] data, string name, bool outdated )
	{
		var shader = new ShaderFile( name );
		var resource = ResourceFile.Read( data );
		shader.EmbeddedSourceReader = new( () => ReadEmbeddedSource( resource ) );
		// The resource version describes the container. Only the stage ABI tells us if its GPU layouts match.
		// The header and programs are in SPRV; resourcecompiler's files had them in DATA, and older Direct3D-only ones in DXBC
		var (block, size) = resource.Has( "SPRV" ) && resource.Find( "SPRV" ).Size > 0 ? resource.Find( "SPRV" )
			: resource.Find( "DATA" ).Size == 0 && resource.Has( "DXBC" ) ? resource.Find( "DXBC" ) : resource.Find( "DATA" );
		// A pair (offset, size) per program, up to the first program: older files have eight (no ninth program), newer nine
		var header = new ByteReader( data, block, block + size );
		var offsets = new (int Offset, int Size)[9];
		var pairs = Math.Clamp( BitConverter.ToInt32( data, block ) / 8, 1, offsets.Length );
		for ( int i = 0; i < pairs; i++ ) offsets[i] = (header.Int(), header.Int());

		var programCount = 7;
		shader.Modes = [];
		for ( int type = 0; type < offsets.Length; type++ )
		{
			if ( offsets[type].Offset == 0 ) continue;

			var start = block + offsets[type].Offset;
			var reader = new ByteReader( data, start );
			if ( reader.Fixed( 4 ) is var magic && magic != "vcs2" ) throw new InvalidDataException( $"{name}: program {(ShaderProgramType)type} isn't VCS ({magic})" );

			var vcs = reader.Int();

			// A geometry or tessellation program an older compile left in the file (black_unlit's VCS 64 geometry stage beside
			// its VCS 65 ones) is never drawn: it's left unread rather than the file refused
			if ( (vcs < ShaderFile.MinVcsVersion || vcs > ShaderFile.MaxVcsVersion) && type is (int)ShaderProgramType.Geometry or (int)ShaderProgramType.Hull or (int)ShaderProgramType.Domain ) continue;
			if ( vcs < ShaderFile.MinVcsVersion || vcs > ShaderFile.MaxVcsVersion ) throw new InvalidDataException( $"{name}: VCS version {vcs}, can read {ShaderFile.MinVcsVersion}..{ShaderFile.MaxVcsVersion}" );
			var abi = reader.Int();
			switch ( ShaderFile.Compatibility( abi, source2: true ) )
			{
				case ShaderLoadAction.Load:
					break;
				case ShaderLoadAction.ConvertPreBorealis:
					shader.Outdated ??= $"{name}: {(ShaderProgramType)type} uses GPU layout ABI {abi}, expected {ShaderFile.AbiVersion} (resource {resource.ResourceVersion})";
					if ( !outdated ) throw new ShaderOutdatedException( shader.Outdated );
					break;
				default:
					throw new InvalidDataException( $"{name}: {(ShaderProgramType)type} has unsupported GPU layout ABI {abi}, expected {ShaderFile.AbiVersion}." );
			}

			shader.VcsVersion = vcs;

			var serialized = reader.UInt();
			if ( (serialized & 1) != 0 ) programCount = Math.Max( programCount, 8 );
			if ( (serialized & 2) != 0 ) programCount = Math.Max( programCount, 9 );

			if ( type == (int)ShaderProgramType.Features )
			{
				shader.Version = reader.Int();
				reader.Skip( reader.Int() + 1 );
				reader.Int();
				for ( int i = 0; i < programCount; i++ ) reader.Int();

				var modes = new ShaderMode[reader.Count( 64 )];
				for ( int i = 0; i < modes.Length; i++ )
				{
					var modeName = reader.Fixed( 64 );
					var fallback = reader.Fixed( 64 );
					var settings = new (string, int)[reader.Count( 64 )];
					for ( int j = 0; j < settings.Length; j++ ) settings[j] = (reader.Fixed( 64 ), reader.Int());
					modes[i] = new ShaderMode { Name = modeName, Fallback = fallback, Settings = settings };
				}

				shader.Modes = modes;
			}

			shader.Programs[type] = ShaderProgramReader.Read( shader, (ShaderProgramType)type, reader, start, vcs, programCount );
		}
		if ( shader.Outdated is not null ) shader.PackageIdentity = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( data ) );
		return shader;
	}

	internal sealed class EmbeddedPrograms
	{
		public Dictionary<string, string> Programs { get; set; }
	}

	// The HLSL block: the compiler's JSON, { "Programs": { "VFX_PROGRAM_VS": "...", ... } }
	static (IReadOnlyDictionary<string, string> Source, string Problem) ReadEmbeddedSource( ResourceFile resource )
	{
		if ( !resource.Has( "HLSL" ) ) return (null, null);
		var block = resource.Block( "HLSL" );
		if ( block.IsEmpty ) return (null, "its embedded source block is empty");

		try
		{
			var programs = System.Text.Json.JsonSerializer.Deserialize( block, ShaderEmbeddedJson.Default.EmbeddedPrograms )?.Programs;
			if ( programs is not null )
			{
				var empty = new List<string>();
				foreach ( var (name, text) in programs )
				{
					if ( name.Length == 0 || text is null ) empty.Add( name );
				}

				foreach ( var name in empty ) programs.Remove( name );
			}

			return programs is { Count: > 0 } ? (programs, null) : (null, "its embedded source names no program");
		}
		catch ( System.Text.Json.JsonException e )
		{
			return (null, $"its embedded source is damaged ({e.Message})");
		}
	}

}
