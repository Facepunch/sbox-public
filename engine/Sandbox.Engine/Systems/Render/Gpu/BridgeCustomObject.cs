using Borealis;
using GpuContext = Borealis.Gpu.GpuContext;

namespace Sandbox.Rendering;

/// <summary>Draws mirrored custom objects in the current mesh layer, including shadow views.</summary>
internal sealed class BridgeCustomObject : CustomObject
{
	public SceneCustomObject Source { get; }

	public BridgeCustomObject( SceneCustomObject source )
	{
		Source = source;
		BoundsExact = source.BoundsExact;
	}

	// Cache the draw delegate across frames.
	Action render;

	internal override void Render( GpuContext context, ViewPass view, MeshLayer layer )
	{
		if ( !Source.IsValid() ) return;

		// Queue overlays for the camera output after post processing.
		if ( !view.IsShadow && (layer.Runs & (MeshRuns.OverlayWithDepth | MeshRuns.OverlayWithoutDepth)) != 0 )
		{
			BorealisVulkanCustomDraw.DeferOverlay( context, view.View, (layer.Runs & MeshRuns.OverlayWithDepth) != 0, Source );
			return;
		}

		var layerType = (SceneLayerType)layer.LayerType;
		if ( layer.Depth || view.IsShadow )
		{
			DrawDepthOnGpu( context, view, layer, render ??= Source.RenderInternal );
			return;
		}

		if ( layerType is not (SceneLayerType.Opaque or SceneLayerType.Translucent) ) return;
		BorealisVulkanCustomDraw.Draw( context, layerType, view.View, render ??= Source.RenderInternal, cameraAttributes: CameraAttributes( view ), lightingWorld: view.World, subWorlds: view.View.SubWorlds );
	}

	/// <summary>Draws a run in one borrowed block. Overlays are deferred individually to camera output.</summary>
	internal override void RenderRun( GpuContext context, ViewPass view, MeshLayer layer, ReadOnlySpan<CustomDraw> run )
	{
		var overlay = !view.IsShadow && (layer.Runs & (MeshRuns.OverlayWithDepth | MeshRuns.OverlayWithoutDepth)) != 0;
		if ( run.Length == 1 || overlay )
		{
			base.RenderRun( context, view, layer, run );
			return;
		}

		var layerType = (SceneLayerType)layer.LayerType;
		if ( layer.Depth || view.IsShadow )
		{
			var shadow = layer.LayerType == MeshLayerType.Shadow;
			BorealisVulkanCustomDraw.DrawRun( context, run, layerType, view.View, layer.ShaderMode, shadow ? view.DepthBias : 0, shadow ? view.SlopeScaledDepthBias : 0, CameraAttributes( view ) );
			return;
		}

		if ( layerType is not (SceneLayerType.Opaque or SceneLayerType.Translucent) ) return;
		BorealisVulkanCustomDraw.DrawRun( context, run, layerType, view.View, cameraAttributes: CameraAttributes( view ), lightingWorld: view.World, subWorlds: view.View.SubWorlds );
	}

	/// <summary>
	/// The attributes of the camera <paramref name="view"/> draws for (<c>SceneCamera.Attributes</c>, with what
	/// <c>Scene.RenderAttributes</c> set): a shadow view's are its main view's, as the meshes in its shadow maps read them.
	/// </summary>
	internal static RenderAttributes CameraAttributes( ViewPass view ) => (view.Root ?? view.View)?.HostView as RenderAttributes;

	/// <summary>
	/// Uses the layer shader mode and shadow bias for depth-only draws. Inherit the colour draw's camera attributes so
	/// animated vertices write matching depth.
	/// </summary>
	internal static void DrawDepthOnGpu( GpuContext context, ViewPass view, MeshLayer layer, Action draw )
	{
		var shadow = layer.LayerType == MeshLayerType.Shadow;
		BorealisVulkanCustomDraw.Draw( context, (SceneLayerType)layer.LayerType, view.View, draw, layer.ShaderMode, shadow ? view.DepthBias : 0, shadow ? view.SlopeScaledDepthBias : 0, CameraAttributes( view ) );
	}
}
