using Borealis.Vulkan;

namespace Sandbox;

/// <summary>Generate image mipmaps without a rendering or scene host.</summary>
internal static class ImageMipmaps
{
	internal static void Generate( CommandList mips, TextureHandle handle, in TextureInfo info, ImageLayout rest, int onlyLayer = -1 )
	{
		var filter = info.Format is Format.R32Float or Format.RG32Float or Format.RGBA32Float or Format.R32Uint or Format.RG32Uint or Format.RGBA32Uint ? Filter.Nearest : Filter.Linear;
		var first = onlyLayer >= 0 ? onlyLayer : 0;
		var layers = onlyLayer >= 0 ? onlyLayer + 1 : info.Dimension switch
		{
			TextureDimension.Texture3D => 1,
			TextureDimension.TextureCube or TextureDimension.TextureCubeArray => 6 * Math.Max( info.Layers, 1 ),
			_ => Math.Max( info.Layers, 1 ),
		};
		for ( int i = 1; i < info.Mips; i++ )
		{
			int sw = Math.Max( info.Width >> (i - 1), 1 ), sh = Math.Max( info.Height >> (i - 1), 1 );
			int dw = Math.Max( info.Width >> i, 1 ), dh = Math.Max( info.Height >> i, 1 );
			mips.Barrier( MipBarrier( handle, i - 1, ImageLayout.ShaderRead, ImageLayout.CopySource ) );
			mips.Barrier( MipBarrier( handle, i, rest, ImageLayout.CopyDestination ) );
			for ( int layer = first; layer < layers; layer++ ) mips.Blit( handle, (0, 0, sw, sh), handle, (0, 0, dw, dh), filter, i - 1, i, layer, layer );
			mips.Barrier( MipBarrier( handle, i - 1, ImageLayout.CopySource, ImageLayout.ShaderRead ) );
			mips.Barrier( MipBarrier( handle, i, ImageLayout.CopyDestination, ImageLayout.ShaderRead ) );
		}
	}

	static TextureBarrier MipBarrier( TextureHandle texture, int mip, ImageLayout from, ImageLayout to ) => new()
	{
		Texture = texture,
		OldLayout = from,
		NewLayout = to,
		SourceStage = PipelineStage.AllCommands,
		SourceAccess = from == ImageLayout.Undefined ? MemoryAccess.None : MemoryAccess.MemoryWrite,
		DestinationStage = PipelineStage.AllCommands,
		DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
		BaseMip = mip,
		MipCount = 1,
	};
}
