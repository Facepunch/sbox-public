using Sandbox.Rendering;

namespace Sandbox;

/// <summary>Paint into a texture using the independent drawing device.</summary>
internal sealed class DrawingTexturePaintContext : Painter.Context
{
	readonly Texture texture;
	readonly DrawingDevice device;
	DrawingTexturePaintContext( Texture texture, DrawingDevice device ) : base( new BorealisPaintCommandList( device ) )
	{
		this.texture = texture;
		this.device = device;
	}

	internal static Painter Begin( Texture texture, IBufferDevice device )
	{
		ThreadSafe.AssertIsMainThread();
		if ( !texture.IsValid ) throw new ObjectDisposedException( nameof( texture ) );
		if ( !texture.IsRenderTarget || texture.Depth != 1 || texture.Mips != 1 || texture.Desc.IsArray || texture.Desc.IsCube || texture.MultisampleType != NativeEngine.RenderMultisampleType.RENDER_MULTISAMPLE_NONE || texture.ImageFormat.IsDepthFormat() )
			throw new InvalidOperationException( "Painting requires a two-dimensional colour render target with one mip." );
		var context = new DrawingTexturePaintContext( texture, (DrawingDevice)device );
		return context.Begin( new Rect( 0, 0, texture.Width, texture.Height ) );
	}

	protected override void OnEnd()
	{
		base.OnEnd();
		try
		{
			if ( CommandList.GetCheckpoint() == 0 ) return;
			if ( device.IsDrawing ) throw new InvalidOperationException( "Texture painting must finish before drawing a window." );
			device.Begin();
			try
			{
				device.Target( texture );
				texture.Flags |= TextureFlags.PremultipliedAlpha;
				CommandList.Execute();
			}
			finally { device.End(); }
		}
		finally { CommandList.Reset(); Batcher.Dispose(); }
	}
}
