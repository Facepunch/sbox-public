using Sandbox.UI;

[Hide]
[Title( "#tool.name.button" )]
[Icon( "radio_button_checked" )]
[ClassName( "buttontool" )]
[Group( "#tool.group.building" )]
public sealed class ButtonTool : EntityPlacementTool<ButtonEntity>
{
	public override bool UseSnapGrid => true;

	[Property, ResourceSelect( Extension = "btndef", AllowPackages = true ), Title( "#tool.name.button" )]
	public string Definition { get; set; } = "entities/button/basic.btndef";

	// the same settings as ButtonEntity, put on the placed button
	[Property, Group( "#tool.setting.group.behavior" ), Title( "#tool.setting.mode" ), Order( 0 )]
	public ButtonMode Mode { get; set; } = ButtonMode.Hold;

	public override string Description => "#tool.hint.buttontool.description";

	protected override void OnStart()
	{
		base.OnStart();
		RegisterPlacementAction( ToolInput.Primary, "#tool.hint.buttontool.place", OnPlace );
		RegisterPlacementAction( ToolInput.Secondary, "#tool.hint.buttontool.place_no_weld", OnPlaceNoWeld );
	}

	void OnPlace() => Place( noWeld: false );
	void OnPlaceNoWeld() => Place( noWeld: true );

	void Place( bool noWeld )
	{
		var select = TraceSelect();
		if ( !select.IsValid() ) return;

		var definition = ResourceLibrary.Get<ButtonDefinition>( Definition );
		if ( definition?.Prefab is null ) return;

		var transform = GetPlacementTransform( select );
		Spawn( select, definition.Prefab, transform, noWeld, WriteConfiguration<ButtonEntity>(), Input.Down( "run" ) );
		ShootEffects( select );
	}

	Transform GetPlacementTransform( SelectionPoint select )
	{
		var surface = select.WorldTransform();
		return new Transform( surface.Position, surface.Rotation );
	}

	protected override void CopyPlacementSettings( ButtonEntity entity )
	{
		Definition = FindDefinition<ButtonDefinition>( entity, x => x.Prefab, checkModel: true ) ?? Definition;
	}

	protected override void DrawPlacementPreview( SelectionPoint select )
	{
		var definition = ResourceLibrary.Get<ButtonDefinition>( Definition );
		if ( definition?.Prefab?.GetScene() is not Scene scene ) return;

		DebugOverlay.GameObject( scene, transform: GetPlacementTransform( select ), castShadows: true, color: Color.White.WithAlpha( 0.9f ) );
	}

	[Rpc.Host( NetFlags.OwnerOnly )]
	public void Spawn( SelectionPoint point, PrefabFile buttonPrefab, Transform transform, bool noWeld, string configuration, bool forceNew = false )
	{
		var input = noWeld ? ToolInput.Secondary : ToolInput.Primary;
		if ( !ShouldPlace( point, forceNew, input, existing =>
		{
			ApplyConfiguration( existing, configuration );
			var renderer = existing.GetComponentInChildren<ModelRenderer>();
			var model = buttonPrefab?.GetScene()?.GetComponentInChildren<ModelRenderer>()?.Model;
			if ( renderer.IsValid() && model is not null ) renderer.Model = model;
		} ) ) return;

		if ( buttonPrefab?.GetScene() is not Scene scene ) return;

		var button = scene.Clone( new CloneConfig { StartEnabled = false } );
		button.Tags.Add( "removable" );
		button.Tags.Add( "constraint" );
		button.WorldTransform = transform;

		ApplyConfiguration( button.GetComponentInChildren<ButtonEntity>( true ), configuration );

		if ( !noWeld )
		{
			var joint = button.AddComponent<FixedJoint>();
			joint.Attachment = Joint.AttachmentMode.LocalFrames;
			joint.LocalFrame2 = point.GetWeldFrame( transform );
			joint.LocalFrame1 = new Transform();
			joint.AngularFrequency = 0;
			joint.LinearFrequency = 0;
			joint.Body = point.GameObject;
			joint.EnableCollision = false;
		}

		ApplyPhysicsProperties( button );
		SetOwner( button );
		button.NetworkSpawn( true, null );
		Track( button );

		var undo = Player.Undo.Create();
		undo.Name = "#tool.name.button";
		undo.Icon = "radio_button_checked";
		undo.Add( button );

		CheckContraptionStats( point.GameObject );

		FirePostToolAction( input );
	}
}
