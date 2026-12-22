using File = Borealis.Source2.Resources.ResourceFile;

namespace Sandbox.Mounting;

/// <summary>Resolves dependencies relative to the mount or archive that supplied the resource.</summary>
public interface IResourceSource
{
	byte[] ReadDependency( string path );
}

/// <summary>Read structured blocks of a compiled resource on demand.</summary>
public sealed class CompiledResource
{
	readonly File file;
	CompiledResource( byte[] bytes ) => file = File.Read( bytes );

	/// <summary>Read the block directory without decoding individual blocks.</summary>
	public static CompiledResource Read( byte[] bytes ) => new( bytes );

	/// <summary>The first block of the given type, or an empty span if missing.</summary>
	public ReadOnlySpan<byte> GetBlock( string name ) => file.Block( name );

	/// <summary>Decode DATA using its schema or KV3. Optional named KV3 blocks return null when absent.</summary>
	public Dictionary<string, object> ReadData( string block = "DATA" )
	{
		if ( block == "DATA" ) return file.ReadData();
		return file.Has( block ) ? File.ReadObject( file.Block( block ) ) : null;
	}
}
