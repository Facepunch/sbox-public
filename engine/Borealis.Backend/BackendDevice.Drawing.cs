using Borealis.Gpu;
using Borealis.Shaders;
using Borealis.Vulkan;

namespace Borealis.Backend;

public sealed partial class BackendDevice
{
	ShaderLibrary IShaderDrawerHost.Shaders => Shaders;
	ShaderDefaults IShaderDrawerHost.Defaults => Defaults;
	bool IShaderDrawerHost.RedrawnEveryFrame => RedrawnEveryFrame.Active;
	int IShaderDrawerHost.ReadyToolsPass( int tools ) => (int)ToolsViewStage.ReadyPass( Shaders, (ToolsPass)tools );
	void IShaderDrawerHost.ApplyToolsPass( ref GraphicsPipelineInfo info, ShaderVariant variant, int tools )
		=> ToolsViewStage.Apply( Shaders, ref info, (ToolsPass)tools, ToolsViews.ShaderColor( variant.Shader?.Name ) );
	ApplyStencil IShaderDrawerHost.ApplyOverlayStencil => DrawingStencil;
	internal static void DrawingStencil( ref GraphicsPipelineInfo info, int stencil ) => ApplyOverlayStencil( ref info, (OverlayStencil)stencil );
	bool IShaderDrawerHost.StencilWritesDepth( int stencil ) => (OverlayStencil)stencil == OverlayStencil.Write;
	bool IShaderDrawerHost.StencilReadsDepth( int stencil ) => (OverlayStencil)stencil == OverlayStencil.Test;
	void IShaderDrawerHost.SetStencilReference( CommandList list, Format depth, int stencil, ShaderPipelineState state )
		=> SetStencilReference( list, depth, (OverlayStencil)stencil, state );
	string IShaderDrawerHost.DrawMarker( ShaderVariant variant ) => DrawMarkers ? DrawMarkerName( variant ) : null;
	void IShaderDrawerHost.CheckConstantSize( ShaderStage stage, string name, int bytes ) => HandFilledConstants.CheckSize( stage, name, bytes );
	void IShaderDrawerHost.TextureTransition( CommandList list, TextureHandle texture, ImageLayout layout, bool barrier )
	{
		if ( GraphMeasure.Listing ) GraphMeasure.Used( list, texture.Index, texture.Generation, null, (int)layout, barrier );
	}
	PipelineHandle IShaderDrawerHost.CreateGraphicsPipeline( in GraphicsPipelineInfo info )
	{
		using var zone = Zones.PipelineCreate.Start();
		return Gpu.CreateGraphicsPipeline( info );
	}
	void IShaderDrawerHost.ConfigureDrawer( ShaderDrawer drawer )
	{
		drawer.ShareMaterialCache( MaterialCache );
		drawer.GeometryDrawer = new BackendSurfaceDrawer( this, drawer );
	}
}
