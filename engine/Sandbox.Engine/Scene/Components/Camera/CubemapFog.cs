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
public class CubemapFog : Component, Component.ExecuteInEditor
{
	[Property]
	public Material Sky
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			UpdateSkyTexture();
		}
	}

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

	/// <summary>
	/// <see cref="Sky"/>'s texture, updated when the sky is set, reloaded or changed in code.
	/// </summary>
	Texture _skyTexture;

	void UpdateSkyTexture() => _skyTexture = Sky?.GetTexture( "g_tSkyTexture" );

	void OnMaterialChanged( Material material )
	{
		if ( material == Sky ) UpdateSkyTexture();
	}

	protected override void OnEnabled()
	{
		Material.Reloaded += OnMaterialChanged;
		Material.SetInCodeChanged += OnMaterialChanged;
		UpdateSkyTexture();
	}

	protected override void OnDisabled()
	{
		Material.Reloaded -= OnMaterialChanged;
		Material.SetInCodeChanged -= OnMaterialChanged;
	}

	internal void SetupCamera( CameraComponent camera, SceneCamera sceneCamera )
	{
		// garry: I don't like making them select a texture, so I try to get the texture
		// from a skybox material.
		var tex = _skyTexture;
		var tint = Tint;

		// Take it straight from the skybox if it's null
		if ( tex is null )
		{
			var skybox = Scene.Get<SkyBox2D>();

			if ( skybox.IsValid() && !skybox.Tags.HasAny( camera.RenderExcludeTags ) )
			{
				tex = skybox.SkyTexture;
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
