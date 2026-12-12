namespace Sandbox.Menu;

/// <summary>
/// Builds and drives the interactive 3D Sandbox menu scene — a live replica of the
/// Flatgrass floating-props background where every prop is physically simulated and interactive.
/// </summary>
public sealed class SandboxMenuScene : Component
{
	[Property] public MapInstance MapLoader { get; set; }
	[Property] public CameraComponent MenuCamera { get; set; }
	[Property] public string MapName { get; set; } = "3819030036";
	[Property, Range( 40, 1200 )] public int PropCount { get; set; } = 900;
	[Property, Range( 1, 80 )] public int PropsPerFrame { get; set; } = 36;

	public bool ZeroGravity { get; private set; } = true;
	public bool IsSceneReady { get; private set; }
	public Vector3 FieldCenter { get; } = new( 0f, 0f, 260f );

	private static readonly Vector3 LookTarget = new( 0f, 0f, 235f );
	private static readonly BBox BuildingExclusion = new( new Vector3( -940f, -940f, -32f ), new Vector3( 940f, 940f, 470f ) );

	private const float OrbitPeriodSeconds = 480f;
	private const float OrbitStartAngleDeg = 224f;
	private const float OrbitBaseRadius = 2050f;
	private const float OrbitRadiusWave = 75f;
	private const float OrbitBaseHeight = 138f;
	private const float OrbitHeightWave = 16f;

	private static readonly string[] WeightedPropModels =
	[
		"models/sbox/bathroom/bathtub/bathtub_01.vmdl",
		"models/sbox/bathroom/bathtub/bathtub_01.vmdl",
		"models/sbox/bathroom/bathtub/bathtub_02.vmdl",
		"models/sbox/home/watermelon/watermelon.vmdl",
		"models/sbox/home/watermelon/watermelon.vmdl",
		"models/sbox/home/watermelon/watermelon.vmdl",
		"models/sbox/warehouse/oil_drums/oil_drum_a.vmdl",
		"models/sbox/warehouse/oil_drums/oil_drum_a.vmdl",
		"models/sbox/warehouse/oil_drums/oil_drum_explosive.vmdl",
		"models/sbox/warehouse/woodencrates/woodencrate_01.vmdl",
		"models/sbox/warehouse/woodencrates/woodencrate_01.vmdl",
		"models/sbox/warehouse/woodencrates/woodencrate_02.vmdl",
		"models/sbox/warehouse/cardboard_carton_01/cardboard_carton_01.vmdl",
		"models/sbox/warehouse/cardboard_carton_02/cardboard_carton_02.vmdl",
		"models/sbox/warehouse/cardboard_carton_03/cardboard_carton_03.vmdl",
		"models/sbox/warehouse/cardboard_carton_04/cardboard_carton_04.vmdl",
		"models/sbox/street/traffic_cone/traffic_cone.vmdl",
		"models/sbox/street/traffic_cone/traffic_cone.vmdl",
		"models/sbox/park/timber_park_bench/timber_park_bench.vmdl",
		"models/sbox/vehicles/wheels/car_tyre/tyre_with_rim.vmdl",
		"models/sbox/vehicles/wheels/car_tyre/car_tyre.vmdl",
		"models/sbox/vehicles/wheels/tractor_wheel/tractor_wheel.vmdl",
		"models/sbox/bathroom/toilet/toilet_01.vmdl",
		"models/sbox/bathroom/toilet/toilet_02.vmdl",
		"models/sbox/bathroom/toilet_a/toilet_a.vmdl",
		"models/sbox/home/wooden_chair/wooden_chair.vmdl",
		"models/sbox/home/wooden_chair/wooden_chair_a.vmdl",
		"models/sbox/home/bentwood_chair/bentwood_chair.vmdl",
		"models/sbox/home/metal_chair/metal_chair.vmdl",
		"models/sbox/home/plastic_chair/plastic_chair.vmdl",
		"models/sbox/office/office_chair/office_chair.vmdl",
		"models/sbox/warehouse/wooden_pallet/pallet.vmdl",
		"models/sbox/warehouse/wooden_pallet/pallet.vmdl",
		"models/sbox/home/wooden_table_01/wooden_table_01.vmdl",
		"models/sbox/street/wheelie_bin/wheelie_bin.vmdl",
		"models/sbox/park/park_bin/park_bin.vmdl",
		"models/sbox/shop/trolley/trolley.vmdl",
		"models/sbox/home/tv/tv.vmdl",
		"models/sbox/home/plastic_bucket/plastic_bucket_a_open.vmdl",
		"models/sbox/industrial/fire_extinguisher/fire_extinguisher.vmdl",
		"models/sbox/industrial/petrol_can/petrol_can_01.vmdl",
		"models/sbox/kitchen/beer_keg/beer_keg_a1.vmdl",
		"models/sbox/home/radiator/radiator.vmdl",
		"models/sbox/vehicles/car_seat/car_seat.vmdl"
	];

	private readonly record struct HeroSpec( string ModelPath, float AngleDeg, float Radius, float Height );

	// Curated hero silhouettes distributed all around Flatgrass's central building.
	private static readonly HeroSpec[] HeroProps =
	[
		// South-West quadrant (initial view matching flatgrass-pan.mp4)
		new( "models/sbox/bathroom/bathtub/bathtub_01.vmdl", 224f, 1680f, 165f ),
		new( "models/sbox/home/watermelon/watermelon.vmdl", 216f, 1580f, 105f ),
		new( "models/sbox/warehouse/oil_drums/oil_drum_explosive.vmdl", 232f, 1780f, 250f ),
		new( "models/sbox/warehouse/woodencrates/woodencrate_01.vmdl", 242f, 1640f, 200f ),

		// West & North-West quadrants
		new( "models/sbox/bathroom/toilet/toilet_01.vmdl", 268f, 1520f, 155f ),
		new( "models/sbox/street/traffic_cone/traffic_cone.vmdl", 288f, 1640f, 85f ),
		new( "models/sbox/park/timber_park_bench/timber_park_bench.vmdl", 312f, 1790f, 185f ),
		new( "models/sbox/vehicles/wheels/car_tyre/tyre_with_rim.vmdl", 336f, 1710f, 100f ),

		// North & North-East quadrants
		new( "models/sbox/bathroom/bathtub/bathtub_02.vmdl", 4f, 1520f, 220f ),
		new( "models/sbox/warehouse/oil_drums/oil_drum_a.vmdl", 32f, 1760f, 140f ),
		new( "models/sbox/shop/trolley/trolley.vmdl", 56f, 1820f, 115f ),
		new( "models/sbox/home/wooden_chair/wooden_chair.vmdl", 82f, 1530f, 195f ),

		// East & South-East / South quadrants
		new( "models/sbox/street/wheelie_bin/wheelie_bin.vmdl", 112f, 1740f, 150f ),
		new( "models/sbox/warehouse/wooden_pallet/pallet.vmdl", 138f, 1840f, 285f ),
		new( "models/sbox/warehouse/woodencrates/woodencrate_02.vmdl", 164f, 1580f, 175f ),
		new( "models/sbox/warehouse/cardboard_carton_01/cardboard_carton_01.vmdl", 188f, 1540f, 130f )
	];

	private enum LoadStage
	{
		Warmup,
		LoadingMap,
		SpawningProps,
		Settling,
		Ready
	}

	private readonly List<MenuFloatingProp> _props = new();
	private readonly Queue<(string ModelPath, Vector3 Position)> _pendingSpawns = new();
	private GameObject _propsRoot;
	private SandboxMenuInteraction _interaction;
	private SandboxMenuOverlay _overlay;
	private LoadStage _stage = LoadStage.Warmup;
	private TimeSince _stageTimer;
	private System.Random _spawnRng;
	private Vector3 _spawnCameraPos;
	private float _cameraElapsed;
	private Vector2 _parallaxOffset;

	public IReadOnlyList<MenuFloatingProp> Props => _props;

	protected override void OnStart()
	{
		_stage = LoadStage.Warmup;
		_stageTimer = 0f;
		IsSceneReady = false;
		MapLoader ??= Scene.GetAllComponents<MapInstance>().FirstOrDefault();
		MenuCamera ??= Scene.Camera ?? Scene.GetAllComponents<CameraComponent>().FirstOrDefault();
		_interaction = Scene.GetAllComponents<SandboxMenuInteraction>().FirstOrDefault();
		_overlay = Scene.GetAllComponents<SandboxMenuOverlay>().FirstOrDefault();

		ApplyPhysicsGravity();
		UpdateCameraTransform( 0f );
	}

	protected override void OnUpdate()
	{
		UpdateCameraTransform( Time.Delta );
		UpdateLazyLoad();
	}

	private void UpdateLazyLoad()
	{
		switch ( _stage )
		{
			case LoadStage.Warmup:
				var videoPlaying = _overlay?.IsVideoReady == true && _stageTimer >= 0.35f;
				if ( !videoPlaying && _stageTimer < 1.25f )
					return;

				EnsureMapLoader();
				_stage = LoadStage.LoadingMap;
				break;

			case LoadStage.LoadingMap:
				if ( !MapLoader.IsValid() || !MapLoader.IsLoaded )
					return;

				WireWarehouseButtons();
				BeginProgressiveSpawn();
				_stage = LoadStage.SpawningProps;
				break;

			case LoadStage.SpawningProps:
				for ( var i = 0; i < PropsPerFrame && _pendingSpawns.Count > 0; i++ )
				{
					var (modelPath, pos) = _pendingSpawns.Dequeue();
					TrySpawnProp( modelPath, pos, _spawnRng );
				}

				if ( _pendingSpawns.Count == 0 )
				{
					_stageTimer = 0f;
					_stage = LoadStage.Settling;
				}
				break;

			case LoadStage.Settling:
				if ( _stageTimer < 0.35f )
					return;

				IsSceneReady = true;
				_stage = LoadStage.Ready;
				break;
		}
	}

	public void ToggleGravity()
	{
		ZeroGravity = !ZeroGravity;
		ApplyPhysicsGravity();

		foreach ( var prop in _props )
		{
			if ( !prop.IsValid() || !prop.Body.IsValid() )
				continue;

			prop.Body.Gravity = !ZeroGravity;

			if ( ZeroGravity )
			{
				prop.Body.Sleeping = false;
				prop.Body.Velocity += Vector3.Up * Random.Shared.Float( 65f, 145f ) + Random.Shared.VectorInSphere( 35f );
				prop.Body.AngularVelocity += Random.Shared.VectorInSphere( 0.6f );
				prop.MarkDisturbed();
			}
			else
			{
				prop.Body.Sleeping = false;
			}
		}
	}

	public void PulseAll( Vector3 origin, float radius = 1100f, float strength = 620f )
	{
		foreach ( var prop in _props )
		{
			if ( !prop.IsValid() || !prop.Body.IsValid() || prop.IsGrabbed )
				continue;

			var delta = prop.WorldPosition - origin;
			var dist = delta.Length;
			if ( dist > radius )
				continue;

			var falloff = 1f - (dist / radius);
			var dir = dist > 1f ? delta / dist : Vector3.Up;

			prop.Body.Sleeping = false;
			prop.Body.Velocity += (dir + Vector3.Up * 0.25f).Normal * strength * falloff;
			prop.Body.AngularVelocity += Random.Shared.VectorInSphere( 4.5f * falloff );
			prop.MarkDisturbed();
		}
	}

	public void ResetProps()
	{
		ZeroGravity = true;
		ApplyPhysicsGravity();
		SpawnPropFieldImmediate();
	}

	private void EnsureMapLoader()
	{
		if ( !MapLoader.IsValid() )
		{
			var mapObj = new GameObject( true, "MapLoader" );
			mapObj.Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
			MapLoader = mapObj.AddComponent<MapInstance>();
			MapLoader.UseMapFromLaunch = false;
			MapLoader.EnableCollision = true;
		}

		if ( string.IsNullOrWhiteSpace( MapLoader.MapName ) )
		{
			MapLoader.MapName = MapName;
		}
	}

	private void WireWarehouseButtons()
	{
		foreach ( var go in Scene.GetAllObjects( true ).ToArray() )
		{
			if ( !go.IsValid() )
				continue;

			var isButton = go.Name.StartsWith( "big_button", StringComparison.OrdinalIgnoreCase )
				|| go.GetComponent<ModelRenderer>()?.Model?.ResourcePath?.Contains( "big_button", StringComparison.OrdinalIgnoreCase ) == true
				|| go.GetComponent<SkinnedModelRenderer>()?.Model?.ResourcePath?.Contains( "big_button", StringComparison.OrdinalIgnoreCase ) == true;

			if ( !isButton )
				continue;

			if ( go.GetComponent<MenuWarehouseButton>().IsValid() )
				continue;

			var button = go.AddComponent<MenuWarehouseButton>();
			button.Initialize( this );
		}
	}

	private void ApplyPhysicsGravity()
	{
		if ( Scene?.PhysicsWorld is { } world )
		{
			world.Gravity = ZeroGravity ? Vector3.Zero : Vector3.Down * 850f;
		}
	}

	private void UpdateCameraTransform( float dt )
	{
		if ( !MenuCamera.IsValid() )
			return;

		_cameraElapsed += dt;

		// Smooth continuous 360-degree orbit around Flatgrass's central building.
		var azimuthDeg = (OrbitStartAngleDeg + _cameraElapsed * (360f / OrbitPeriodSeconds)) % 360f;
		var azimuthRad = azimuthDeg.DegreeToRadian();
		var orbitRadius = OrbitBaseRadius + MathF.Sin( _cameraElapsed * MathF.Tau / 240f ) * OrbitRadiusWave;
		var height = OrbitBaseHeight + MathF.Sin( _cameraElapsed * MathF.Tau / 210f ) * OrbitHeightWave;

		var camPos = new Vector3(
			LookTarget.x + MathF.Cos( azimuthRad ) * orbitRadius,
			LookTarget.y + MathF.Sin( azimuthRad ) * orbitRadius,
			height
		);

		var baseRot = Rotation.LookAt( (LookTarget - camPos).Normal, Vector3.Up );

		// Subtle cursor parallax while not dragging a prop so aiming stays locked during grabs.
		var targetParallax = Vector2.Zero;
		if ( _interaction?.IsDraggingProp != true && Screen.Width > 0 && Screen.Height > 0 )
		{
			var norm = new Vector2(
				(Mouse.Position.x / Screen.Width - 0.5f).Clamp( -0.5f, 0.5f ),
				(Mouse.Position.y / Screen.Height - 0.5f).Clamp( -0.5f, 0.5f )
			);
			targetParallax = new Vector2( -norm.y * 0.9f, -norm.x * 1.2f );
		}

		var lerpT = dt > 0f ? 1f - MathF.Exp( -2.5f * dt ) : 1f;
		_parallaxOffset = Vector2.Lerp( _parallaxOffset, targetParallax, lerpT );

		MenuCamera.WorldPosition = camPos;
		MenuCamera.WorldRotation = baseRot * Rotation.From( _parallaxOffset.x, _parallaxOffset.y, 0f );
	}

	private void PreparePropContainer()
	{
		if ( _propsRoot.IsValid() )
		{
			_propsRoot.Destroy();
		}

		_props.Clear();
		_pendingSpawns.Clear();

		_propsRoot = new GameObject( true, "FloatingProps" );
		_propsRoot.Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;

		_spawnCameraPos = MenuCamera.IsValid() ? MenuCamera.WorldPosition : new Vector3( -1520f, -1450f, 150f );
		_spawnRng = new System.Random( 42069 );
	}

	private void BuildPropSpawnQueue()
	{
		var placedPositions = new List<Vector3>( PropCount );

		// 1. Queue curated hero props distributed all around the building.
		foreach ( var hero in HeroProps )
		{
			var angleRad = hero.AngleDeg.DegreeToRadian();
			var pos = new Vector3(
				LookTarget.x + MathF.Cos( angleRad ) * hero.Radius,
				LookTarget.y + MathF.Sin( angleRad ) * hero.Radius,
				hero.Height
			);
			if ( !IsClearSpawnPosition( pos, _spawnCameraPos, placedPositions, 46f ) )
				continue;

			_pendingSpawns.Enqueue( (hero.ModelPath, pos) );
			placedPositions.Add( pos );
		}

		// 2. Queue surrounding sky & courtyard shells with tumbling Sandbox props.
		var attempts = 0;
		var maxAttempts = PropCount * 14;

		while ( _pendingSpawns.Count < PropCount && attempts < maxAttempts )
		{
			attempts++;

			var pos = PickLayeredPosition( _spawnRng, _pendingSpawns.Count );
			if ( !IsClearSpawnPosition( pos, _spawnCameraPos, placedPositions, 46f ) )
				continue;

			var modelPath = WeightedPropModels[_spawnRng.Next( WeightedPropModels.Length )];
			_pendingSpawns.Enqueue( (modelPath, pos) );
			placedPositions.Add( pos );
		}
	}

	private void BeginProgressiveSpawn()
	{
		PreparePropContainer();
		BuildPropSpawnQueue();
	}

	private void SpawnPropFieldImmediate()
	{
		PreparePropContainer();
		BuildPropSpawnQueue();

		while ( _pendingSpawns.Count > 0 )
		{
			var (modelPath, pos) = _pendingSpawns.Dequeue();
			TrySpawnProp( modelPath, pos, _spawnRng );
		}
	}

	private Vector3 PickLayeredPosition( System.Random rng, int index )
	{
		var band = index % 10;
		var angleDeg = (index * 137.508f + Lerp( rng, -14f, 14f )) % 360f;
		var angle = angleDeg.DegreeToRadian();

		if ( band < 4 )
		{
			// Close crisp foreground ring right in front of the orbiting camera.
			var r = Lerp( rng, 1280f, 1880f );
			var z = Lerp( rng, 38f, 440f );
			return new Vector3( LookTarget.x + MathF.Cos( angle ) * r, LookTarget.y + MathF.Sin( angle ) * r, z );
		}

		if ( band < 7 )
		{
			// Midground ring around the building walls and upper air.
			var r = Lerp( rng, 980f, 1680f );
			var z = Lerp( rng, 65f, 680f );
			return new Vector3( LookTarget.x + MathF.Cos( angle ) * r, LookTarget.y + MathF.Sin( angle ) * r, z );
		}

		if ( band == 7 )
		{
			// Overhead cloud floating above the central building roof.
			var r = Lerp( rng, 100f, 980f );
			var z = Lerp( rng, 480f, 880f );
			return new Vector3( LookTarget.x + MathF.Cos( angle ) * r, LookTarget.y + MathF.Sin( angle ) * r, z );
		}

		// Outer surround beyond the orbit for soft bokeh background depth.
		var farR = Lerp( rng, 2220f, 3450f );
		var farZ = Lerp( rng, 95f, 940f );
		return new Vector3( LookTarget.x + MathF.Cos( angle ) * farR, LookTarget.y + MathF.Sin( angle ) * farR, farZ );
	}

	private static float Lerp( System.Random rng, float min, float max )
	{
		return min + (float)rng.NextDouble() * (max - min);
	}

	private static bool IsClearSpawnPosition( Vector3 pos, Vector3 cameraPos, List<Vector3> existing, float minSpacing )
	{
		if ( pos.Distance( cameraPos ) < 190f )
			return false;

		var horizDist = new Vector2( pos.x - LookTarget.x, pos.y - LookTarget.y ).Length;
		if ( MathF.Abs( horizDist - OrbitBaseRadius ) < 175f && pos.z > 70f && pos.z < 235f )
			return false;

		if ( BuildingExclusion.Contains( pos ) )
			return false;

		var minSq = minSpacing * minSpacing;
		foreach ( var other in existing )
		{
			if ( pos.DistanceSquared( other ) < minSq )
				return false;
		}

		return true;
	}

	private bool TrySpawnProp( string modelPath, Vector3 position, System.Random rng = null )
	{
		var model = Model.Load( modelPath );
		if ( model is null || model.IsError )
			return false;

		rng ??= Random.Shared;

		var go = new GameObject( true, System.IO.Path.GetFileNameWithoutExtension( modelPath ) );
		go.Parent = _propsRoot;
		go.Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		go.Tags.Add( "menuprop" );

		var rot = Rotation.From(
			Lerp( rng, -55f, 55f ),
			Lerp( rng, 0f, 360f ),
			Lerp( rng, -55f, 55f )
		);
		go.WorldTransform = new Transform( position, rot );

		var renderer = go.AddComponent<ModelRenderer>();
		renderer.Model = model;

		if ( model.Physics is { Parts.Count: > 0 } )
		{
			var collider = go.AddComponent<ModelCollider>();
			collider.Model = model;
		}
		else
		{
			var box = go.AddComponent<BoxCollider>();
			var bounds = model.Bounds;
			box.Center = bounds.Center;
			box.Scale = bounds.Size.ComponentMax( new Vector3( 8f ) );
		}

		var body = go.AddComponent<Rigidbody>();
		body.Gravity = !ZeroGravity;
		body.LinearDamping = 0.45f;
		body.AngularDamping = 0.28f;

		var baseSpin = new Vector3(
			Lerp( rng, -0.10f, 0.10f ),
			Lerp( rng, -0.10f, 0.10f ),
			Lerp( rng, -0.10f, 0.10f )
		);
		body.AngularVelocity = baseSpin;

		var driftAxis = new Vector3(
			Lerp( rng, -1f, 1f ),
			Lerp( rng, -1f, 1f ),
			Lerp( rng, -0.6f, 0.8f )
		).Normal;

		var floater = go.AddComponent<MenuFloatingProp>();
		floater.MenuScene = this;
		floater.HomePosition = position;
		floater.DriftAxis = driftAxis;
		floater.DriftAmplitude = Lerp( rng, 6f, 16f );
		floater.DriftSpeed = Lerp( rng, 0.05f, 0.14f );
		floater.DriftPhase = Lerp( rng, 0f, MathF.Tau );
		floater.BaseSpin = baseSpin;
		floater.Body = body;

		_props.Add( floater );
		return true;
	}
}
