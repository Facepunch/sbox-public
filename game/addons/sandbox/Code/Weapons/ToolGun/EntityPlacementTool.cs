/// <summary>
/// Updates an entity of the tool's own type in place, or places another while Shift is held.
/// </summary>
public abstract class EntityPlacementTool<T> : ToolMode where T : Component
{
	static readonly string[] IgnoreCollision = ["collision"];
	protected virtual bool IgnoreOtherConstraints => true;
	public override IEnumerable<string> TraceIgnoreTags => IgnoreOtherConstraints ? IgnoreCollision : base.TraceIgnoreTags;

	T _hovered;
	SelectionPoint _aimPoint;
	HighlightOutline _outline;

	protected override SceneTraceResult RunSelectionTrace( SceneTrace trace )
	{
		var hit = trace.Run();
		// Several placement tools tag their entities as constraints. Only pass through unrelated ones.
		if ( IgnoreOtherConstraints && hit.Hit && hit.HasTag( "constraint" ) && !FindEntity( hit.GameObject ).IsValid() )
			return trace.WithoutTags( IgnoreConstraintTags ).Run();

		return hit;
	}

	protected virtual T FindEntity( GameObject hit ) => hit.IsValid() ? hit.GetComponentInParent<T>( true ) : null;

	protected override bool ShouldDisplaySnapGrid( GameObject go ) =>
		(Input.Down( "run" ) || !FindEntity( go ).IsValid()) && base.ShouldDisplaySnapGrid( go );

	protected void RegisterPlacementAction( ToolInput input, string hint, Action place ) => RegisterPlacementAction( input, () => hint, place );

	protected void RegisterPlacementAction( ToolInput input, Func<string> hint, Action place )
	{
		var primary = input == ToolInput.Primary;
		var updateHint = primary ? "#tool.hint.update_settings" : "#tool.hint.copy_settings";
		RegisterAction( input, () => _hovered.IsValid() ? updateHint : hint(), () =>
		{
			if ( !primary && _hovered.IsValid() )
			{
				CopyPlacementSettings( _hovered );
				// Selecting the definition can load prefab defaults. Apply the entity's settings last.
				CopyConfiguration( _hovered );
				this.SaveCookies();
				ShootEffects( _aimPoint );
				return;
			}

			if ( !LimitsSystem.CanPlace( this, _hovered.IsValid() ) ) return;
			place();
		} );
	}

	protected override IEnumerable<ToolHint> ExtraHints => _hovered.IsValid() ? [new( "#tool.hint.place_another", ["run", "attack1"] )] : [];

	public sealed override void OnControl()
	{
		var point = TraceSelect();
		_aimPoint = point;
		var target = Input.Down( "run" ) ? null : FindEntity( point.GameObject );
		if ( target != _hovered || (target.IsValid() && !_outline.IsValid()) )
		{
			_hovered = target;
			if ( target.IsValid() )
			{
				if ( !_outline.IsValid() ) _outline = ObjectHighlight.Create( GameObject );
				_outline.Show( target.GameObject, HighlightStyle.Hovered );
			}
			else
			{
				_outline.Hide();
			}
		}

		base.OnControl();
		if ( target.IsValid() ) DrawHoveredPreview( target );
		else if ( point.IsValid() ) DrawPlacementPreview( point );
	}

	protected abstract void CopyPlacementSettings( T entity );

	protected static string FindDefinition<TDefinition>( T entity, Func<TDefinition, PrefabFile> prefabOf, bool checkModel = false )
		where TDefinition : GameResource
	{
		var definitions = ResourceLibrary.GetAll<TDefinition>();
		var source = entity.GameObject.PrefabInstanceSource;
		var original = definitions.FirstOrDefault( x => prefabOf( x )?.ResourcePath == source && source is not null );
		if ( original is not null && !checkModel ) return original.ResourcePath;

		// A button can change model in place, and older objects may have lost their prefab link.
		var model = entity.GetComponentInChildren<ModelRenderer>()?.Model;
		if ( model is null ) return original?.ResourcePath;

		bool Matches( TDefinition x ) => prefabOf( x )?.GetScene()?.GetComponentInChildren<ModelRenderer>()?.Model == model;
		if ( original is not null && Matches( original ) ) return original.ResourcePath;
		return definitions.FirstOrDefault( Matches )?.ResourcePath ?? original?.ResourcePath;
	}

	protected abstract void DrawPlacementPreview( SelectionPoint point );

	/// <summary>
	/// Draws extra feedback on an existing entity while it's hovered.
	/// </summary>
	protected virtual void DrawHoveredPreview( T entity ) { }

	protected override void OnDisabled()
	{
		base.OnDisabled();
		_outline?.Destroy();
		_outline = null;
		_hovered = null;
	}

	/// <summary>
	/// Checks the host action and updates a matching target. Returns true when a new object should be placed.
	/// </summary>
	protected bool ShouldPlace( SelectionPoint point, bool forceNew, ToolInput input, Action<T> update )
	{
		if ( !CanTarget( point ) || !point.IsValid() ) return false;

		var entity = forceNew ? null : FindEntity( point.GameObject );
		if ( !entity.IsValid() ) return FireToolAction( input );
		if ( input != ToolInput.Primary || !CanTarget( entity.GameObject ) || !FireToolAction( input, updatingExisting: true ) ) return false;

		update( entity );
		entity.GameObject.Network.Refresh();
		FirePostToolAction( input );
		return false;
	}
}
