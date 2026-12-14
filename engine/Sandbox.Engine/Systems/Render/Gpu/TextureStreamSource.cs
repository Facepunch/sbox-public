using Borealis.Content;
using Borealis.Source2.Materials;
using System.Runtime.CompilerServices;

namespace Sandbox;

/// <summary>Retains the original search path for mip reads, including copies made before the first draw.</summary>
internal sealed record TextureStreamSource( ContentFiles Files, string Path )
{
	static readonly ConditionalWeakTable<Texture, TextureStreamSource> sources = new();

	internal static TextureStreamSource SourceOf( Texture texture ) => sources.TryGetValue( texture, out var source ) ? source : null;

	internal static Texture Load( ContentFiles files, string path )
	{
		if ( RenderBackend.Default is BorealisVulkanRenderBackend { Services.StreamTextures: true } )
		{
			// Small files fit in the first read. Larger ones need only the resource blocks
			// to describe the texture and decide whether it has a streamable mip chain.
			const int prefixSize = 4096;
			if ( files.TryReadPrefix( path, prefixSize ) is not { } prefix ) return null;
			if ( prefix.Length < prefixSize ) return EngineTextureServices.FromVtex( prefix );
			var size = TextureHeader.BytesNeeded( prefix );
			if ( size > prefix.Length )
			{
				prefix = files.TryReadPrefix( path, size );
				if ( prefix is null ) return null;
			}
			if ( TextureFile.CanStream( prefix ) )
			{
				var texture = EngineTextureServices.FromVtex( TextureHeader.Read( prefix ) );
				sources.Add( texture, new TextureStreamSource( files, path ) );
				return texture;
			}
		}

		return files.TryRead( path ) is { } bytes ? EngineTextureServices.FromVtex( bytes ) : null;
	}

	internal static bool Copy( Texture from, Texture to )
	{
		if ( !sources.TryGetValue( from, out var source ) )
		{
			sources.Remove( to );
			return false;
		}

		sources.AddOrUpdate( to, source );
		return true;
	}

	// A partial update needs all the texels outside the region being written.
	internal static void Detach( Texture texture, bool preservePixels )
	{
		if ( !sources.TryGetValue( texture, out var source ) ) return;
		if ( preservePixels && source.Files.TryRead( source.Path ) is { } bytes )
			texture.InitialPixels = TextureFile.ReadMipChain( bytes, out _ );
		sources.Remove( texture );
		texture.ContentsVersion++;
		RenderBackend.ReleaseEverywhere( texture );
	}
}
