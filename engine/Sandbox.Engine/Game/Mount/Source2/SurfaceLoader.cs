using Borealis.Source2.Materials;
using Borealis.Source2.Resources;

namespace Sandbox.Mounting.Source2;

sealed class PostProcessLoader( Content content, string profile ) : ResourceLoader<Source2Mount>
{
	protected override object Load() => content.ReadDependency( profile ) is { } bytes
		? Host.CreatePostProcessMaterial( Path, ResourceFile.Read( bytes ).ReadData() ) : null;
}

sealed class SurfaceLoader( Content content, string file ) : ResourceLoader<Source2Mount>
{
	Texture ResolveTexture( string path ) => content.FindDependency( path, ResourceType.Texture ) is { } uri ? Texture.Load( uri, false ) : null;

	protected override object Load()
	{
		if ( Type == ResourceType.Texture )
		{
			var texture = content.ReadTexture( file );
			// Scenes can reference textures from either the map or the shared game archives.
			texture?.SetResourceIdentity( Path );
			return texture;
		}

		if ( content.Read( file ) is not { } bytes ) return null;
		var data = MaterialFile.Read( bytes );
		var material = Material.FromVmat( Path, data, Host.ResolveShader( data.Shader ), ResolveTexture );
		if ( material is null ) return null;

		// A runtime material has no compiled shader flags. Lit draws use the map's
		// probes unless the material opts out or the draw has its own baked lighting.
		if ( !data.IntAttributes.ContainsKey( "NeedsLightProbe" ) && data.Ints.GetValueOrDefault( "F_UNLIT" ) == 0 )
			material.Attributes.Set( "NeedsLightProbe", 1 );

		Host.ConfigureMaterial( material, data.Shader );
		return material;
	}
}
