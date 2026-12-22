namespace Borealis.Shaders;

/// <summary>An optional content-format adapter for shader descriptions and their compiled programs.</summary>
public interface IShaderReader
{
	/// <summary>Read compiled bytes. Outdated descriptions may only be returned when explicitly permitted.</summary>
	ShaderFile Read( byte[] data, string name, bool allowOutdated = false );
}
