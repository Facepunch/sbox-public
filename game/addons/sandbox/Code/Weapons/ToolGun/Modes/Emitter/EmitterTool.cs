using Sandbox.UI;

[Hide]
[Title( "#tool.name.emitter" )]
[Icon( "air" )]
[ClassName( "emittertool" )]
[Group( "#tool.group.building" )]
public sealed class EmitterTool : EntityPlacementTool<EmitterEntity>
{
	private const string DefaultBaseDef = "entities/emitter/sprinkler.smemit";

	public override bool UseSnapGrid => true;

	/// <summary>
	/// The physical emitter body to spawn (model + physics).
	/// </summary>
	[Property, ResourceSelect( Extension = "smemit", AllowPackages = true ), Title( "#tool.setting.base" ), Description( "#tool.setting.emittertool.basedef.description" )]
	public string BaseDef { get; set; } = DefaultBaseDef;

	/// <summary>
	/// The particle/VFX effect the emitter will produce.
	/// </summary>
	[Property, ResourceSelect( Extension = "semit", AllowPackages = true ), Title( "#tool.setting.effect" ), Description( "#tool.setting.emittertool.effectdef.description" )]
	public string EffectDef { get; set; } = "entities/particles/sparks.semit";

	[Property, Title( "#entity.property.mode" ), Description( "#entity.description.mode" )]
	public EmitMode Mode { get; set; } = EmitMode.Toggle;

	[Property, Title( "#entity.property.toggleinput" ), Description( "#entity.description.toggleinput" ), Group( "#entity.group.input" )]
	public ClientInput ToggleInput { get; set; }

	[Property, Title( "#entity.property.holdinput" ), Description( "#entity.description.holdinput" ), Group( "#entity.group.input" )]
	public ClientInput HoldInput { get; set; }

	[Property, Title( "#entity.property.repeat" ), Description( "#entity.description.repeat" ), Range( 0, 10 ), Step( 0.05f )]
	public float RepeatInterval { get; set; }

	[Property, Title( "#entity.property.manualon" ), Description( "#entity.description.manualon" )]
	public bool ManualOn { get; set; }

	public override string Description => "#tool.hint.emittertool.description";

	protected override void OnEnabled()
	{
		base.OnEnabled();

		if ( string.Equals( BaseDef, "entities/emitter/basic.smemit", StringComparison.OrdinalIgnoreCase )
			&& ResourceLibrary.Get<ScriptedEmitterModel>( BaseDef ) is null )
			BaseDef = DefaultBaseDef;
	}

	protected override void OnStart()
	{
		base.OnStart();

		RegisterPlacementAction( ToolInput.Primary, "#tool.hint.emittertool.place", OnPlace );
		RegisterPlacementAction( ToolInput.Secondary, "#tool.hint.emittertool.place_no_weld", OnPlaceNoWeld );
	}

	void OnPlace()
	{
		var select = TraceSelect();
		if ( !select.IsValid() ) return;

		var baseDef = ResourceLibrary.Get<ScriptedEmitterModel>( BaseDef );
		if ( baseDef == null ) return;

		var pos = select.WorldTransform();
		var placementTrans = new Transform( pos.Position );
		placementTrans.Rotation = pos.Rotation;

		var effectDef = ResourceLibrary.Get<ScriptedEmitter>( EffectDef );
		Spawn( select, baseDef.Prefab, effectDef, placementTrans, false, Input.Down( "run" ), WriteConfiguration<EmitterEntity>() );
		ShootEffects( select );
	}

	void OnPlaceNoWeld()
	{
		var select = TraceSelect();
		if ( !select.IsValid() ) return;

		var baseDef = ResourceLibrary.Get<ScriptedEmitterModel>( BaseDef );
		if ( baseDef == null ) return;

		var pos = select.WorldTransform();
		var placementTrans = new Transform( pos.Position );
		placementTrans.Rotation = pos.Rotation;

		var effectDef = ResourceLibrary.Get<ScriptedEmitter>( EffectDef );
		Spawn( select, baseDef.Prefab, effectDef, placementTrans, true, Input.Down( "run" ), WriteConfiguration<EmitterEntity>() );
		ShootEffects( select );
	}

	protected override void CopyPlacementSettings( EmitterEntity entity )
	{
		BaseDef = FindDefinition<ScriptedEmitterModel>( entity, x => x.Prefab ) ?? BaseDef;
		if ( entity.Emitter is { } effect ) EffectDef = effect.ResourcePath;
	}

	protected override void DrawPlacementPreview( SelectionPoint select )
	{
		var baseDef = ResourceLibrary.Get<ScriptedEmitterModel>( BaseDef );
		if ( baseDef == null ) return;

		var pos = select.WorldTransform();
		var placementTrans = new Transform( pos.Position );
		placementTrans.Rotation = pos.Rotation;

		DebugOverlay.GameObject( baseDef.Prefab.GetScene(), transform: placementTrans, castShadows: true, color: Color.White.WithAlpha( 0.9f ) );
	}

	[Rpc.Host( NetFlags.OwnerOnly )]
	public void Spawn( SelectionPoint point, PrefabFile emitterPrefab, ScriptedEmitter effect, Transform tx, bool noWeld, bool forceNew = false, string configuration = null )
	{
		var input = noWeld ? ToolInput.Secondary : ToolInput.Primary;
		if ( !ShouldPlace( point, forceNew, input, existing =>
		{
			if ( effect is not null ) existing.Emitter = effect;
			ApplyConfiguration( existing, configuration );
		} ) ) return;

		if ( emitterPrefab == null )
			return;

		var go = emitterPrefab.GetScene().Clone();
		go.Tags.Add( "removable" );
		go.Tags.Add( "constraint" );
		go.WorldTransform = tx;

		var emitter = go.GetComponent<EmitterEntity>( true );
		ApplyConfiguration( emitter, configuration );
		if ( emitter.IsValid() && effect != null )
		{
			emitter.Emitter = effect;
		}

		ApplyPhysicsProperties( go );

		SetOwner( go );
		go.NetworkSpawn( true, null );

		if ( !noWeld )
		{
			var joint = go.AddComponent<FixedJoint>();
			joint.Attachment = Joint.AttachmentMode.LocalFrames;
			joint.LocalFrame2 = point.GetWeldFrame( tx );
			joint.LocalFrame1 = new Transform();
			joint.AngularFrequency = 0;
			joint.LinearFrequency = 0;
			joint.Body = point.GameObject;
			joint.EnableCollision = false;
		}

		Track( go );

		var undo = Player.Undo.Create();
		undo.Name = "#tool.name.emitter";
		undo.Icon = "air";
		undo.Add( go );

		CheckContraptionStats( point.GameObject );

		FirePostToolAction( input );
	}
}
