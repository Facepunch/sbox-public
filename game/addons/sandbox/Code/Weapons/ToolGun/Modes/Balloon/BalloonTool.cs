using Sandbox.UI;

[Icon( "bubble_chart" )]
[Title( "#tool.name.balloon" )]
[ClassName( "balloon" )]
[Group( "#tool.group.building" )]
public sealed class BalloonTool : EntityPlacementTool<BalloonEntity>
{
	protected override bool IgnoreOtherConstraints => false;
	public override bool UseSnapGrid => true;
	[Property, ResourceSelect( Extension = "bdef", AllowPackages = true ), Title( "#tool.name.balloon" )]
	public string Definition { get; set; } = "entities/balloon/basic.bdef";

	[Range( 0, 500 ), Step( 1 )]
	[Property, Sync, Title( "#tool.setting.length" )]
	public float Length { get; set; } = 50.0f;

	[Range( -10, 10 )]
	[Property, Sync, Title( "#tool.setting.force" )]
	public float Force { get; set; } = 1.0f;

	[Property, Sync, Title( "#tool.setting.rigid" )]
	public bool Rigid { get; set; } = false;

	[Property, Sync, Title( "#tool.setting.tint" )]
	public Color Tint { get; set; } = Color.White;

	public override string Description => "#tool.hint.balloon.description";

	Color _previewTint = Color.Random;

	protected override void OnStart()
	{
		base.OnStart();

		RegisterPlacementAction( ToolInput.Primary, "#tool.hint.balloon.place_rope", OnPlaceWithRope );
		RegisterPlacementAction( ToolInput.Secondary, "#tool.hint.balloon.place", OnPlaceWithoutRope );
	}

	protected override void OnEnabled()
	{
		base.OnEnabled();
		_previewTint = Color.Random;
	}

	/// <summary>
	/// At the aimed point, turned about the vertical so the balloon's front faces the player.
	/// </summary>
	Transform PlacementTransform( SelectionPoint select )
	{
		var position = select.WorldTransform().Position;
		var toPlayer = (Player.EyeTransform.Position - position).WithZ( 0f );

		// looking straight down on it there's no direction to face, keep the old placement
		if ( toPlayer.LengthSquared < 0.01f ) return new Transform( position );

		// the balloon's front is its forward axis
		return new Transform( position, Rotation.FromYaw( Rotation.LookAt( toPlayer.Normal ).Yaw() ) );
	}

	void OnPlaceWithRope()
	{
		var select = TraceSelect();
		if ( !select.IsValid() ) return;

		var thrusterDef = ResourceLibrary.Get<BalloonDefinition>( Definition );
		if ( thrusterDef == null ) return;

		var placementTx = PlacementTransform( select );

		Spawn( select, thrusterDef.Prefab, placementTx, true, _previewTint, Input.Down( "run" ) );
		ShootEffects( select );
		PlayPlaceSound();
		_previewTint = Color.Random;
	}

	void OnPlaceWithoutRope()
	{
		var select = TraceSelect();
		if ( !select.IsValid() ) return;

		var thrusterDef = ResourceLibrary.Get<BalloonDefinition>( Definition );
		if ( thrusterDef == null ) return;

		var placementTx = PlacementTransform( select );

		Spawn( select, thrusterDef.Prefab, placementTx, false, _previewTint, Input.Down( "run" ) );
		ShootEffects( select );
		PlayPlaceSound();
		_previewTint = Color.Random;
	}

	const string PlaceSound = "weapons/toolgun/sounds/toolgun.mode.balloon.shoot.sound";

	[Rpc.Broadcast( NetFlags.OwnerOnly )]
	void PlayPlaceSound() => Toolgun?.PlayModeSound( PlaceSound );

	protected override void CopyPlacementSettings( BalloonEntity entity )
	{
		Definition = FindDefinition<BalloonDefinition>( entity, x => x.Prefab ) ?? Definition;
		Tint = entity.Prop.Tint;
		Force = entity.GetComponent<PhysicalProperties>()?.GravityScale ?? entity.GetComponent<Rigidbody>()?.GravityScale ?? Force;
		if ( entity.GetComponent<SpringJoint>() is { } joint )
		{
			Length = joint.MaxLength;
			Rigid = !entity.GetComponent<VerletRope>().IsValid();
		}
	}

	protected override void DrawPlacementPreview( SelectionPoint select )
	{
		var thrusterDef = ResourceLibrary.Get<BalloonDefinition>( Definition );
		if ( thrusterDef == null ) return;

		var placementTx = PlacementTransform( select );

		var previewTint = Tint == Color.White ? _previewTint : Tint;
		DebugOverlay.GameObject( thrusterDef.Prefab.GetScene(), transform: placementTx, castShadows: true, color: previewTint.WithAlpha( 0.9f ) );
	}

	[Rpc.Host( NetFlags.OwnerOnly )]
	public void Spawn( SelectionPoint point, PrefabFile thrusterPrefab, Transform tx, bool withRope, Color spawnTint, bool forceNew = false )
	{
		var input = withRope ? ToolInput.Primary : ToolInput.Secondary;
		if ( !ShouldPlace( point, forceNew, input, existing => UpdateBalloon( existing, spawnTint ) ) ) return;

		var player = Player;
		if ( player?.Undo is not { } undoStack ) return;

		var go = thrusterPrefab.GetScene().Clone( global::Transform.Zero, startEnabled: false );
		go.Tags.Add( "removable" );
		go.WorldTransform = Rigid && withRope ? tx.WithPosition( tx.Position + Vector3.Up * Length ) : tx;

		if ( withRope )
		{
			var anchor = new GameObject( false, "anchor" );
			anchor.Parent = point.GameObject;
			anchor.LocalTransform = point.LocalTransform;

			var joint = go.AddComponent<SpringJoint>();
			joint.Body = anchor;
			joint.Frequency = 0;
			joint.Damping = 0;
			joint.EnableCollision = true;

			var cleanup = go.AddComponent<ConstraintCleanup>();
			cleanup.Attachment = anchor;
			cleanup.DestroyOnDetach = false; // popping the balloon we're tied to should only cut the string
			go.AddComponent<RopeGibDropper>();

			const float ropeWidth = 0.4f;
			var lineRenderer = go.AddComponent<LineRenderer>();
			lineRenderer.Points = [go, anchor];
			lineRenderer.Width = ropeWidth;
			lineRenderer.Color = Color.White;
			lineRenderer.Lighting = true;
			lineRenderer.CastShadows = true;
			lineRenderer.Texturing = lineRenderer.Texturing with { Material = Material.Load( "materials/default/rope01.vmat" ), WorldSpace = true, UnitsPerTexture = 32 };
			lineRenderer.Face = SceneLineObject.FaceMode.Cylinder;

			SetRopeSettings( go, joint, lineRenderer );
			SetOwner( anchor );
			anchor.NetworkSpawn( true, null );
		}

		ApplyPhysicsProperties( go );

		SetOwner( go );
		go.NetworkSpawn( true, null );

		ApplyBalloonSettings( go, spawnTint );

		Track( go );

		var undo = undoStack.Create();
		undo.Name = "#tool.name.balloon";
		undo.Add( go );

		player.PlayerData?.AddStat( "tool.balloon.place" );

		FirePostToolAction( input );
	}

	void UpdateBalloon( BalloonEntity balloon, Color spawnTint )
	{
		var go = balloon.GameObject;
		ApplyBalloonSettings( go, spawnTint );
		var joint = go.GetComponent<SpringJoint>();
		var line = go.GetComponent<LineRenderer>();
		if ( joint.IsValid() && line.IsValid() && joint.Body.IsValid() )
			SetRopeSettings( go, joint, line );
	}

	void ApplyBalloonSettings( GameObject go, Color spawnTint )
	{
		var tint = Tint == Color.White ? spawnTint : Tint;

		foreach ( var c in go.GetComponentsInChildren<Prop>( true ) )
		{
			c.Tint = tint;
		}

		foreach ( var c in go.GetComponentsInChildren<Rigidbody>( true ) )
		{
			c.GravityScale = Force;
		}

		var props = go.GetOrAddComponent<PhysicalProperties>();
		props.GravityScale = Force;
	}

	void SetRopeSettings( GameObject go, SpringJoint joint, LineRenderer line )
	{
		joint.MinLength = Rigid ? Length : 0;
		joint.MaxLength = Length;
		joint.RestLength = Length;

		var rope = go.GetComponent<VerletRope>();
		if ( Rigid )
		{
			rope?.Destroy();
			line.UseVectorPoints = false;
			line.Enabled = true;
			return;
		}

		// Curve the drawn rope between its simulated points, so it bends instead of kinking
		line.SplineInterpolation = 4;

		rope ??= go.AddComponent<VerletRope>();
		rope.Attachment = joint.Body;
		rope.LengthOverride = MathF.Max( 1f, Length );
		rope.SegmentCount = Math.Clamp( MathX.CeilToInt( Length / 16f ), 4, 48 );
		rope.Radius = 0.4f;
		rope.LinkedRenderer = line;
	}
}
