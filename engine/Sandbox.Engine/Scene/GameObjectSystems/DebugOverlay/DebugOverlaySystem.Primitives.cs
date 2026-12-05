namespace Sandbox;

public partial class DebugOverlaySystem
{
	// Update and fixed-update drawings expire independently. Lines have two depth modes. Points share the same two depth modes.
	readonly SceneDynamicObject[] _updatePrimitives = new SceneDynamicObject[4];
	readonly SceneDynamicObject[] _fixedPrimitives = new SceneDynamicObject[4];

	SceneDynamicObject GetBatch( bool overlay, bool points = false )
	{
		var batches = inFixedUpdate ? _fixedPrimitives : _updatePrimitives;
		ref var batch = ref batches[(points ? 2 : 0) + (overlay ? 1 : 0)];
		if ( !batch.IsValid() )
		{
			batch = new SceneDynamicObject( Scene.SceneWorld ) { Material = points ? PointMaterial : LineMaterial };
			batch.RenderLayer = overlay ? SceneRenderLayer.OverlayWithoutDepth : SceneRenderLayer.OverlayWithDepth;
			batch.Flags.CastShadows = false;
			batch.Flags.IncludeInCubemap = false;
			batch.Tags.Add( "debugoverlay" );
			batch.Init( points ? Graphics.PrimitiveType.Points : Graphics.PrimitiveType.Lines );
			if ( points )
			{
				batch.Attributes.Set( "TextureColor", Sandbox.Texture.White );
				batch.Attributes.SetCombo( "D_NO_ZTEST", overlay ? 1 : 0 );
			}
		}
		else if ( !batch.RenderingEnabled )
		{
			batch.Clear();
			batch.RenderingEnabled = true;
		}

		return batch;
	}

	static void ResetBatches( SceneDynamicObject[] batches, bool dispose = false )
	{
		for ( int i = 0; i < batches.Length; i++ )
		{
			var batch = batches[i];
			if ( !batch.IsValid() ) continue;
			if ( dispose || !batch.RenderingEnabled )
			{
				batch.Delete();
				batches[i] = null;
			}
			else
			{
				batch.RenderingEnabled = false;
			}
		}
	}
}
