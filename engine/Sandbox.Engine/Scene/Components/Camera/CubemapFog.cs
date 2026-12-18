namespace Sandbox;

// TODO - requires camera component
/// <summary>
/// Legacy cubemap fog retained for existing scenes. Use <see cref="Fog"/> for new fog effects.
/// </summary>
[Obsolete( "Use Fog instead." ), Hide]
[Expose]
[Title( "Cubemap Fog" )]
[Category( "Post Processing" )]
[Icon( "foggy" )]
public class CubemapFog : Component
{
	[Property]
	public Material Sky { get; set; } = null;

	[Property, Range( 0, 1 )]
	public float Blur { get; set; } = 0.5f;

	[Property]
	public float StartDistance { get; set; } = 10.0f;

	[Property]
	public float EndDistance { get; set; } = 4096.0f;

	[Property]
	public float FalloffExponent { get; set; } = 1.0f;

	[Property]
	public float HeightWidth { get; set; } = 0.0f;

	[Property]
	public float HeightStart { get; set; } = 2000.0f;

	[Property]
	public float HeightExponent { get; set; } = 2.0f;

	[Property]
	public Color Tint { get; set; } = Color.White;

	(Material Material, ulong Frame, int SetInCode, int Shader) _skyTextureKey;
	Texture _skyTexture;

	Texture SkyTexture( Material material )
	{
		if ( material is null ) return null;

		var key = (material, Application.FrameCount, material.SetInCodeVersion, material.ShaderVersion);
		if ( key != _skyTextureKey )
		{
			_skyTextureKey = key;
			_skyTexture = material.GetTexture( "g_tSkyTexture" );
		}

		return _skyTexture;
	}

	internal void SetupCamera( CameraComponent camera, SceneCamera sceneCamera )
	{
		// garry: I don't like making them select a texture, so I try to get the texture
		// from a skybox material.
		var tex = SkyTexture( Sky );
		var tint = Tint;

		// Take it straight from the skybox if it's null
		if ( tex is null )
		{
			var skybox = Scene.Get<SkyBox2D>();

			if ( skybox.IsValid() && !skybox.Tags.HasAny( camera.RenderExcludeTags ) )
			{
				tex = SkyTexture( skybox.SkyMaterial );
				tint *= skybox.Tint;
			}
		}

		sceneCamera.CubemapFog.Enabled = tex is not null;
		sceneCamera.CubemapFog.Texture = tex;
		sceneCamera.CubemapFog.StartDistance = StartDistance;
		sceneCamera.CubemapFog.EndDistance = EndDistance;
		sceneCamera.CubemapFog.FalloffExponent = FalloffExponent;
		sceneCamera.CubemapFog.LodBias = 1 - Blur;
		sceneCamera.CubemapFog.HeightStart = HeightStart;
		sceneCamera.CubemapFog.HeightWidth = HeightWidth;
		sceneCamera.CubemapFog.HeightExponent = HeightExponent;
		sceneCamera.CubemapFog.Transform = WorldTransform.WithRotation( Transform.World.Rotation.Conjugate ).WithScale( 1 );
		sceneCamera.CubemapFog.Tint = tint;
	}

}
