using Borealis.Source2.Materials;

namespace Sandbox.Mounting;

public abstract partial class Source2Mount
{
	sealed class SurfaceAsset( Content content, string file ) : ResourceLoader<Source2Mount>
	{
		Texture ResolveTexture( string path ) => Host.FindDependency( path, ResourceType.Texture ) is { } uri ? Texture.Load( uri, false ) : null;

		protected override object Load()
		{
			if ( content.Read( file ) is not { } bytes ) return null;
			if ( Type == ResourceType.Texture ) return Texture.FromVtex( bytes );
			var data = MaterialFile.Read( bytes );
			var material = Material.FromVmat( Path, data, Host.ResolveShader( data.Shader ), ResolveTexture );
			if ( material is not null ) Host.ConfigureMaterial( material, data.Shader );
			return material;
		}
	}
}
