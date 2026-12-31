using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.ModelMeshes;

static class MaterialNames
{
	/// <summary>A material's name as meshes have it, or as it is if it can't be one.</summary>
	public static string Fix( string name )
	{
		try
		{
			return ResourceNames.Fix( name, "vmat" );
		}
		catch ( ArgumentException )
		{
			return name;
		}
	}
}
