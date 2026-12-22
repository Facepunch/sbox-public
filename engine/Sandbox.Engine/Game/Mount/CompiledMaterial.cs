using File = Borealis.Source2.Materials.MaterialFile;

namespace Sandbox.Mounting;

/// <summary>Resolves a material's texture references in the source mount.</summary>
public interface ITextureSource
{
	Texture ResolveTexture( string path );
}

/// <summary>Read compiled material parameters before selecting a runtime shader.</summary>
public sealed class CompiledMaterial
{
	readonly File data;
	CompiledMaterial( byte[] bytes ) => data = File.Read( bytes );

	public static CompiledMaterial Read( byte[] bytes ) => new( bytes );
	public string Shader => data.Shader;

	public Material Create( string name, string shader, ITextureSource source )
	{
		ArgumentNullException.ThrowIfNull( source );
		return EngineMaterialServices.FromVmat( name, data, shader, source.ResolveTexture );
	}
}
