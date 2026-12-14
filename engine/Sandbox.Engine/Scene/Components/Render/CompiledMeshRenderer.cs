namespace Sandbox;

/// <summary>
/// A compiled draw with authored lightmap coordinates that needs its own place in the render order.
/// </summary>
[Hide]
internal sealed class CompiledMeshRenderer : ModelRenderer
{
	[Property] public int? OverlayOrder { get; set; }
	[Property] public bool Lightmapped { get; set; }

	protected override void UpdateObject()
	{
		base.UpdateObject();
		if ( !SceneObject.IsValid() ) return;
		if ( Lightmapped ) SceneObject.SetLightmap( Scene.Lightmap?.VisibleTextures );
		if ( OverlayOrder is { } order )
		{
			SceneObject.Attributes.Set( "RenderOrder", order );
			SceneObject.SetToolLayerMatch( new StringToken( "StaticOverlayLayer" ).Value );
		}
	}
}
