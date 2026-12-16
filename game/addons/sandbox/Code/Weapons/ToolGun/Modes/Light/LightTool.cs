using Sandbox.UI;

/// <summary>Places a point light on a rope, a spotlight welded to the surface, or either as a loose physics object.</summary>
[Hide, Title( "#tool.name.light" ), Icon( "lightbulb" ), ClassName( "lighttool" ), Group( "#tool.group.building" )]
public sealed class LightTool : EntityPlacementTool<Component>
{
	public enum LightType
	{
		[Title( "#entity.name.pointlightentity" )]
		Point,
		[Title( "#entity.name.spotlightentity" )]
		Spot
	}

	const string PointPrefab = "entities/sents/lights/bulblight.prefab";
	const string SpotPrefab = "entities/sents/lights/spotlight.prefab";
	const float SpotDepth = 5.4f;

	protected override bool IgnoreOtherConstraints => false;
	public override bool UseSnapGrid => true;

	[Property, Title( "#tool.setting.light_type" ), Description( "#tool.setting.light_type.description" ), Order( -1 )]
	public LightType Type { get; set; } = LightType.Point;

	[Property, Range( 0, 512 ), Step( 1 ), Title( "#tool.setting.light_rope_length" ), Order( -1 ), ShowIf( nameof( Type ), LightType.Point )]
	public float RopeLength { get; set; } = 64f;

	[Property, Title( "#tool.setting.light_input" ), Description( "#tool.setting.light_input.description" ), Group( "#tool.setting.group.inputs" ), Order( 0 )]
	public ClientInput Toggle { get; set; }

	[Property, Title( "#tool.setting.light_toggle" ), Description( "#tool.setting.light_toggle.description" ), Group( "#tool.setting.group.inputs" ), Order( 0 ), ShowIf( nameof( Type ), LightType.Point )]
	public bool ToggleMode { get; set; } = true;

	[Property, Title( "#tool.setting.tint" ), Description( "#entity.description.color" ), Group( "#entity.group.light" ), Order( 2 )]
	public Color Color { get; set; } = Color.White;

	[Property, Range( 0, 50 ), Step( 0.1f ), Title( "#entity.property.brightness" ), Description( "#entity.description.brightness" ), Group( "#entity.group.light" ), Order( 2 )]
	public float Brightness { get; set; } = 1f;

	[Property, Range( 0, 10000 ), Step( 1 ), Title( "#entity.property.radius" ), Description( "#entity.description.radius" ), Group( "#entity.group.light" ), Order( 2 )]
	public float Radius { get; set; } = 512f;

	[Property, Range( 0, 90 ), Title( "#entity.property.angle" ), Description( "#entity.description.angle" ), Group( "#entity.group.light" ), Order( 2 ), ShowIf( nameof( Type ), LightType.Spot )]
	public float Angle { get; set; } = 35f;

	[Property, Range( 0, 16 ), Step( 0.1f ), Title( "#entity.property.attenuation" ), Description( "#entity.description.attenuation" ), Group( "#entity.group.light" ), Order( 2 )]
	public float Attenuation { get; set; } = 2.4f;

	[Property, Range( 1000, 12000 ), Step( 1 ), Title( "#entity.property.temperature" ), Description( "#entity.description.temperature" ), Group( "#entity.group.light" ), Order( 2 )]
	[SliderGradient( "#ff4400", "#ff890e", "#ffb270", "#ffdabf", "#ffffff", "#cadbff", "#bfd4ff",
		Positions = new float[] { 0, 1000f / 11000, 2000f / 11000, 3500f / 11000, 0.5f, 9000f / 11000, 1 } )]
	public float Temperature { get; set; } = 6500f;

	[Property, Title( "#entity.property.shadows" ), Description( "#entity.description.shadows" ), Group( "#entity.group.light" ), Order( 2 )]
	public bool Shadows { get; set; }

	[Property, Title( "#entity.property.on" ), Description( "#entity.description.on" ), Group( "#entity.group.light" )]
	public bool On { get; set; } = true;

	[Property, Title( "#entity.property.turnon" ), Description( "#entity.description.turnon" ), Group( "#entity.group.state" )]
	public ClientInput TurnOn { get; set; }

	[Property, Title( "#entity.property.turnoff" ), Description( "#entity.description.turnoff" ), Group( "#entity.group.state" )]
	public ClientInput TurnOff { get; set; }

	[Property, Title( "#entity.property.animated" ), Description( "#entity.description.animated" ), ToggleGroup( "Animated", Label = "#entity.group.animation" )]
	public bool Animated { get; set; }

	[Property, Title( "#entity.property.animationpattern" ), Description( "#entity.description.animationpattern" ), ToggleGroup( "Animated", Label = "#entity.group.animation" )]
	public LightAnimationPattern AnimationPattern { get; set; } = LightAnimationPattern.Flicker;

	[Property, Title( "#entity.property.animationspeed" ), Description( "#entity.description.animationspeed" ), Range( 0, 10 ), ToggleGroup( "Animated", Label = "#entity.group.animation" )]
	public float AnimationSpeed { get; set; } = 1;

	[Property, Title( "#entity.property.animationoffset" ), Description( "#entity.description.animationoffset" ), Range( 0, 5 ), ToggleGroup( "Animated", Label = "#entity.group.animation" )]
	public float AnimationOffset { get; set; }

	[Property, Title( "#entity.property.castshadows" ), Description( "#entity.description.castshadows" ), Group( "#entity.group.rendering" )]
	public ModelRenderer.ShadowRenderType CastShadows { get; set; } = ModelRenderer.ShadowRenderType.On;

	public override string Description => "#tool.hint.light.description";
	public static float ClampLength( float length ) => float.IsFinite( length ) ? length.Clamp( 0f, 512f ) : 64f;

	protected override void OnStart()
	{
		base.OnStart();
		RegisterPlacementAction( ToolInput.Primary, () => Type == LightType.Spot ? "#tool.hint.light.place_weld" : "#tool.hint.light.place_rope", () => Place( true ) );
		RegisterPlacementAction( ToolInput.Secondary, "#tool.hint.light.place_free", () => Place( false ) );
	}

	protected override Component FindEntity( GameObject hit ) =>
		hit.IsValid() ? hit.GetComponentInParent<PointLightEntity>( true ) ?? (Component)hit.GetComponentInParent<SpotLightEntity>( true ) : null;

	static PrefabFile GetPrefab( LightType type ) => ResourceLibrary.Get<PrefabFile>( type == LightType.Spot ? SpotPrefab : PointPrefab );

	void Place( bool attach )
	{
		var point = TraceSelect();
		if ( !point.IsValid() ) return;
		var configuration = Type == LightType.Spot ? WriteConfiguration<SpotLightEntity>() : WriteConfiguration<PointLightEntity>();
		PlaceOrUpdate( point, Type, attach, RopeLength, configuration, Input.Down( "run" ) );
		ShootEffects( point );
	}

	static Transform PlacementTransform( SelectionPoint point, LightType type, bool attach, float length )
	{
		var surface = point.WorldTransform();
		if ( type == LightType.Spot )
			return new Transform( surface.Position + surface.Forward * SpotDepth, surface.Rotation );

		// SelectionPoint.Forward is the surface normal. The bulb extends along local Z;
		// its fitting at the origin faces the rope/attachment surface.
		var rotation = Rotation.LookAt( surface.Rotation.Up, surface.Forward );
		return new Transform( surface.Position + surface.Forward * (attach ? MathF.Max( ClampLength( length ), 2f ) : 2f), rotation );
	}

	protected override void CopyPlacementSettings( Component entity )
	{
		Type = entity is SpotLightEntity ? LightType.Spot : LightType.Point;
		if ( entity.GetComponent<LightToolRope>()?.Joint is { } joint )
			RopeLength = joint.MaxLength;
	}

	protected override void DrawPlacementPreview( SelectionPoint point )
	{
		if ( GetPrefab( Type )?.GetScene() is not Scene scene ) return;
		var tx = PlacementTransform( point, Type, true, RopeLength );
		DebugOverlay.GameObject( scene, transform: tx, castShadows: false, color: Color.White.WithAlpha( 0.75f ) );
		if ( Type == LightType.Point ) DebugOverlay.Line( point.WorldPosition(), tx.Position, Color.White.WithAlpha( 0.65f ) );
	}

	[Rpc.Host( NetFlags.OwnerOnly )]
	public void PlaceOrUpdate( SelectionPoint point, LightType type, bool attach, float length, string configuration, bool forceNew = false )
	{
		if ( !point.IsValid() || !Player.IsValid() || !Enum.IsDefined( type ) ) return;
		var input = attach ? ToolInput.Primary : ToolInput.Secondary;

		if ( !ShouldPlace( point, forceNew, input, existing =>
		{
			ApplyConfiguration( existing, configuration );
			if ( type == LightType.Point ) existing.GetComponent<LightToolRope>()?.SetLength( length );
		} ) ) return;

		if ( GetPrefab( type )?.GetScene() is not Scene scene ) return;
		var go = scene.Clone( new CloneConfig { StartEnabled = false } );
		go.Tags.Add( "removable" );
		go.WorldTransform = PlacementTransform( point, type, attach, length );
		var light = FindEntity( go );
		if ( !light.IsValid() ) { go.Destroy(); return; }
		ApplyConfiguration( light, configuration );

		ApplyPhysicsProperties( go );
		var body = go.GetComponent<Rigidbody>( true );
		body.Enabled = true;
		body.MotionEnabled = true;
		body.Gravity = true;
		Ownable.Set( go, Player.Network.Owner );
		if ( attach && type == LightType.Spot ) Weld( go, point );
		else if ( attach ) AttachRope( go, point, length );

		go.NetworkSpawn( true, null );
		Track( go );
		var undo = Player.Undo.Create();
		undo.Name = "#tool.name.light";
		undo.Icon = "lightbulb";
		undo.Add( go );
		if ( attach && !point.IsWorld ) CheckContraptionStats( point.GameObject );
		FirePostToolAction( input );
	}

	static void Weld( GameObject light, SelectionPoint point )
	{
		var joint = light.AddComponent<FixedJoint>();
		joint.Attachment = Joint.AttachmentMode.LocalFrames;
		joint.LocalFrame1 = new Transform();
		joint.LocalFrame2 = point.GetWeldFrame( light.WorldTransform );
		joint.AngularFrequency = 0;
		joint.LinearFrequency = 0;
		joint.Body = point.GameObject;
		joint.EnableCollision = false;
	}

	static void AttachRope( GameObject light, SelectionPoint point, float length )
	{
		var anchor = new GameObject( false, "light rope anchor" );
		anchor.Parent = point.GameObject;
		anchor.LocalTransform = point.LocalTransform;

		var joint = light.AddComponent<SpringJoint>();
		joint.Body = anchor;
		joint.Frequency = 0;
		joint.Damping = 0;
		joint.EnableCollision = true;

		var cleanup = light.AddComponent<ConstraintCleanup>();
		cleanup.Attachment = anchor;
		cleanup.DestroyOnDetach = false;

		const float width = 0.3f;
		var line = light.AddComponent<LineRenderer>();
		line.Points = [light, anchor];
		line.Width = width;
		line.Color = Color.White;
		line.Lighting = true;
		line.CastShadows = true;
		line.SplineInterpolation = 4;
		line.Texturing = line.Texturing with { Material = Material.Load( "materials/default/rope01.vmat" ), WorldSpace = true, UnitsPerTexture = 32 };
		line.Face = SceneLineObject.FaceMode.Cylinder;

		var rope = light.AddComponent<VerletRope>();
		rope.Attachment = anchor;
		rope.LinkedRenderer = line;
		rope.Radius = width;
		var settings = light.AddComponent<LightToolRope>();
		settings.Joint = joint;
		settings.Rope = rope;
		settings.SetLength( length );
		Ownable.Set( anchor, light.GetComponent<Ownable>()?.Owner );
		anchor.NetworkSpawn( true, null );
	}
}
