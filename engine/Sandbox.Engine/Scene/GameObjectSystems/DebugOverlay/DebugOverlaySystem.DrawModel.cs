namespace Sandbox;

public partial class DebugOverlaySystem
{
	/// <summary>
	/// Draw model in the world
	/// </summary>
	public void Model( Model model, Color color = new Color(), float duration = 0, Transform transform = default, bool overlay = false, bool castShadows = true, Material materialOveride = default, Transform[] localBoneTransforms = default )
	{
		if ( transform == default ) transform = Transform.Zero;
		if ( color == default ) color = Color.White;

		// Reuse single-frame models. One drawn with a custom pose is posed again below, and only reused for posed draws
		var posed = localBoneTransforms != null;
		var pooled = duration <= 0 && model is not null;
		var so = pooled ? TakePooledModel( model, posed ) : null;
		var reused = so is not null;
		if ( so is null )
		{
			so = new SceneModel( Scene.SceneWorld, model, transform );
		}
		else
		{
			so.RenderingEnabled = true;
			so.ClearMaterialOverride();

			if ( so.Transform != transform )
			{
				so.Transform = transform;

				// Skinned meshes draw from world-space bones. Move those with the preview (a posed draw's update does)
				if ( !posed && model.BoneCount > 0 )
					so.FinishBoneUpdate();
			}
		}

		so.Flags.CastShadows = castShadows;
		so.ColorTint = color;
		so.RenderLayer = overlay ? SceneRenderLayer.OverlayWithoutDepth : SceneRenderLayer.Default;

		if ( posed )
		{
			// A reused model doesn't advance: it stays as a new one is, its animation (face, events) where the first update left it
			so.Update( reused ? 0f : 0.1f, (so, localBoneTransforms), static s =>
			{
				for ( int i = 0; i < s.localBoneTransforms.Length; i++ )
				{
					s.so.SetParentSpaceBone( i, s.localBoneTransforms[i] );
				}
			} );
		}

		if ( materialOveride is not null )
			so.SetMaterialOverride( materialOveride );

		Add( duration, so, pooled, posed );
	}
}
