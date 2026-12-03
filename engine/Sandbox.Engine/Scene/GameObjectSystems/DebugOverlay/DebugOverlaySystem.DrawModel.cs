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

		// Reuse single-frame models drawn without a custom pose.
		var pooled = duration <= 0 && localBoneTransforms == null && model is not null;
		var so = pooled ? TakePooledModel( model ) : null;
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

				// Skinned meshes draw from world-space bones. Move those with the preview.
				if ( model.BoneCount > 0 )
					so.FinishBoneUpdate();
			}
		}

		so.Flags.CastShadows = castShadows;
		so.ColorTint = color;
		so.RenderLayer = overlay ? SceneRenderLayer.OverlayWithoutDepth : SceneRenderLayer.Default;

		if ( localBoneTransforms != null )
		{
			so.Update( 0.1f, () =>
			{
				for ( int i = 0; i < localBoneTransforms.Length; i++ )
				{
					so.SetParentSpaceBone( i, localBoneTransforms[i] );
				}
			} );
		}

		if ( materialOveride is not null )
			so.SetMaterialOverride( materialOveride );

		Add( duration, so, pooled );
	}
}
