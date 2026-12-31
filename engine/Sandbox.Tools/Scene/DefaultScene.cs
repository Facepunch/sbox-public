namespace Editor;

/// <summary>
/// What a new scene starts with: a sun, a sky, a floor that fades into the horizon and a camera.
/// </summary>
internal static class DefaultScene
{
	const string SkyMaterial = "materials/skybox/skybox_gradient_01.vmat";
	const string FloorMaterial = "materials/dev/grid_blockout.vmat";
	const float FloorSize = 5120;
	const float FloorThickness = 16;

	/// <summary>
	/// Adds the default objects to an empty scene.
	/// </summary>
	public static void Populate( Scene scene )
	{
		using var scope = scene.Push();

		var sun = Create( scene, "Sun", new Transform( Vector3.Up * 512, Rotation.From( 44, 55, 0 ) ) ).AddComponent<DirectionalLight>();
		sun.LightColor = new Color( 1.25f, 1.2f, 1.13f );
		sun.SkyColor = new Color( 0.23f, 0.28f, 0.36f );

		var sky = Create( scene, "Sky" ).AddComponent<SkyBox2D>();
		sky.SkyMaterial = Material.Load( SkyMaterial );

		// Hides the edge of the floor
		var fog = Create( scene, "Fog" ).AddComponent<Fog>();
		fog.Mode = Sandbox.Rendering.FogMode.Distance;
		fog.DistanceRange = new Vector2( 1000, FloorSize * 0.5f );
		fog.ColorSource = FogColorSource.SceneSky;

		var floor = Create( scene, "Floor" ).AddComponent<MeshComponent>();
		floor.Mesh = CreateFloor();
		floor.Color = new Color( 0.27f, 0.37f, 0.54f );

		var eye = new Vector3( -370, -250, 190 );
		var camera = Create( scene, "Camera", new Transform( eye, Rotation.LookAt( new Vector3( 50, -5, 40 ) - eye ) ) );
		camera.AddComponent<CameraComponent>();
		camera.AddComponent<AmbientOcclusion>();
	}

	/// <summary>
	/// A scene file holding the default objects.
	/// </summary>
	public static SceneFile CreateFile()
	{
		var scene = Scene.CreateEditorScene();

		try
		{
			Populate( scene );
			return scene.CreateSceneFile();
		}
		finally
		{
			scene.Destroy();
		}
	}

	static GameObject Create( Scene scene, string name, Transform? transform = null )
	{
		var go = scene.CreateObject();
		go.Name = name;
		go.LocalTransform = transform ?? Transform.Zero;
		return go;
	}

	/// <summary>
	/// A slab whose top is at the origin.
	/// </summary>
	static PolygonMesh CreateFloor()
	{
		var material = Material.Load( FloorMaterial );
		var half = FloorSize * 0.5f;
		var mesh = new PolygonMesh();

		var v = mesh.AddVertices(
			new( -half, -half, -FloorThickness ), new( half, -half, -FloorThickness ), new( half, half, -FloorThickness ), new( -half, half, -FloorThickness ),
			new( -half, -half, 0 ), new( half, -half, 0 ), new( half, half, 0 ), new( -half, half, 0 ) );

		foreach ( var (a, b, c, d) in new[] { (4, 5, 6, 7), (3, 2, 1, 0), (0, 1, 5, 4), (1, 2, 6, 5), (2, 3, 7, 6), (3, 0, 4, 7) } )
		{
			mesh.SetFaceMaterial( mesh.AddFace( v[a], v[b], v[c], v[d] ), material );
		}

		mesh.TextureAlignToGrid( Transform.Zero );
		return mesh;
	}
}
