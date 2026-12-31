namespace Editor;

partial class SceneViewWidget
{
	SceneViewWidget _contextSource;
	Widget _prefabBar;
	bool _showingInstance;
	readonly List<(Model Model, Transform Transform)> _surroundings = [];

	internal static void AddPrefabContextOption( Menu menu, GameObject go )
	{
		while ( go.IsValid() && !go.IsPrefabInstanceRoot ) go = go.Parent;
		if ( !go.IsValid() || SceneEditorSession.Active.IsPlaying ) return;
		var asset = AssetSystem.FindByPath( go.PrefabInstanceSource );
		if ( asset is null || asset.IsProcedural ) return;

		menu.AddOption( "Edit Prefab in Context", "edit", () => Current?.OpenInContext( go ) );
	}

	bool OpenInContext( GameObject go )
	{
		if ( !go.IsValid() || go.Scene != Session.Scene || Session.IsPlaying ) return false;
		var asset = AssetSystem.FindByPath( go.PrefabInstanceSource );
		if ( asset is null || asset.IsProcedural || !asset.TryLoadResource<PrefabFile>( out var prefab ) ) return false;

		for ( var view = this; view.IsValid(); view = view._contextSource )
			if ( view.Session.Scene.Source == prefab ) return false;

		EditorScene.OpenPrefab( prefab );
		EditorEvent.Run( "sceneview.editprefab", this, go );
		return true;
	}

	internal bool ActivateObject( GameObject hit )
	{
		var root = Session.EditingInstance;
		if ( !hit.IsValid() || (root is not null && !hit.IsAncestor( root )) )
			return ExitEditInPlace();

		// Enter the outermost unopened level, even when the trace hit a nested child.
		GameObject target = null;
		for ( var go = hit; go.IsValid() && go != root && go != Session.Scene; go = go.Parent )
			if ( Session.IsInstance( go ) || go.IsPrefabInstanceRoot ) target = go;

		if ( target is null ) return false;
		if ( target.IsPrefabInstanceRoot ) return OpenInContext( target );

		Session.EditingInstance = target;
		Session.Selection.Clear();
		UpdatePrefabBar();
		return true;
	}

	GameObject ParentInstance( GameObject root )
	{
		for ( var go = root.Parent; go.IsValid() && go != Session.Scene; go = go.Parent )
			if ( Session.IsInstance( go ) ) return go;

		return null;
	}

	internal bool ExitEditInPlace()
	{
		if ( Session.EditingInstance is { } root )
		{
			Session.EditingInstance = ParentInstance( root );
			Session.Selection.Set( root );
			UpdatePrefabBar();
			return true;
		}

		if ( !_contextSource.IsValid() ) return false;
		ReturnToScene();
		return true;
	}

	[Event( "sceneview.editprefab" )]
	void EditPrefab( SceneViewWidget source, GameObject instance )
	{
		if ( Session != SceneEditorSession.Active || !Session.IsPrefabSession ) return;
		_contextSource = source;
		_surroundings.Clear();
		var placement = instance.WorldTransform;
		var root = Session.Scene.WorldTransform;

		Transform InPrefab( Transform world ) => root.ToWorld( placement.ToLocal( world ) );

		// Context is only a visual reference. It must never enter the prefab or its selection.
		void Add( Component component, Model model )
		{
			if ( !component.Active || !model.IsValid() ) return;
			var go = component.GameObject;
			if ( go == instance || go.IsAncestor( instance ) || go.Flags.HasFlag( GameObjectFlags.Hidden ) || go.Tags.Has( "hidden" ) ) return;
			_surroundings.Add( (model, InPrefab( component.WorldTransform )) );
		}

		foreach ( var mesh in instance.Scene.GetAllComponents<MeshComponent>() ) Add( mesh, mesh.Model );
		foreach ( var renderer in instance.Scene.GetAllComponents<ModelRenderer>() ) Add( renderer, renderer.Model );

		var from = (source.LastSelectedViewportWidget ?? source._viewports.Values.First()).State;
		var viewport = LastSelectedViewportWidget ?? _viewports.Values.First();
		var to = viewport.State;
		var camera = InPrefab( new Transform( from.CameraPosition, from.CameraRotation ) );
		to.View = from.View;
		to.CameraOrthoHeight = from.CameraOrthoHeight;
		to.CameraPosition = camera.Position;
		to.CameraRotation = camera.Rotation;
		UpdatePrefabBar();
		if ( EditorWindow.IsFullscreen( source ) ) EditorWindow.SetFullscreen( this );
		viewport.Focus();
	}

	void BuildPrefabBar()
	{
		_prefabBar = Layout.Add( new Widget() );
		_prefabBar.FixedHeight = Theme.ControlHeight + 10;
		_prefabBar.Layout = Layout.Row();
		_prefabBar.Layout.Margin = new Sandbox.UI.Margin( 8, 5 );
		_prefabBar.Layout.Spacing = 6;
		_prefabBar.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.WidgetBackground );
			Paint.DrawRect( _prefabBar.LocalRect );
			return true;
		};
		UpdatePrefabBar();
	}

	void UpdatePrefabBar()
	{
		var instance = Session.EditingInstance;
		if ( !_contextSource.IsValid() ) _contextSource = null;

		var row = _prefabBar.Layout;
		row.Clear( true );
		_showingInstance = instance is not null;
		_prefabBar.Visible = _showingInstance || _contextSource is not null;
		if ( !_showingInstance && _contextSource is null ) return;

		var parentName = instance is null ? _contextSource.Session.Scene.Name : ParentInstance( instance )?.Name ?? Session.Scene.Name;
		var back = row.Add( new Button( Paint.GetElidedText( parentName, 240 ), "arrow_back" ) );
		back.ToolTip = $"Return to {parentName}";
		back.Tint = Theme.WidgetBackground;
		back.SetStyles( "padding: 0 8px;" );
		back.FixedHeight = Theme.ControlHeight;
		back.Clicked = () => ExitEditInPlace();

		row.Add( new IconLabel( "chevron_right" ) { FixedSize = 16, IconSize = 16, Foreground = Theme.TextLight } );
		row.Add( new IconLabel( "view_in_ar" ) { FixedSize = 16, IconSize = 16, Foreground = Theme.TextSelected } );
		var name = instance?.Name ?? Session.Scene.Name;
		var title = row.Add( new Label( name ), 1 );
		title.HorizontalSizeMode = SizeMode.Flexible;
		title.ToolTip = name;
		title.SetStyles( "font-weight: bold;" );
		if ( instance is not null ) return;

		var save = row.Add( new Button.Primary( "Save Prefab", "save" ) );
		save.SetStyles( "padding: 0 10px;" );
		save.FixedHeight = Theme.ControlHeight;
		save.Clicked = () => Session.Save( false );
	}

	void ReturnToScene()
	{
		var parent = _contextSource;
		ClearContext();
		if ( !parent.IsValid() ) return;

		parent.Session.MakeActive();
		if ( EditorWindow.IsFullscreen( this ) ) EditorWindow.SetFullscreen( parent );
		parent.LastSelectedViewportWidget?.Focus();
	}

	void ClearContext()
	{
		_contextSource = null;
		_surroundings.Clear();
		UpdatePrefabBar();
	}

	internal void DrawPrefabContext()
	{
		if ( _showingInstance && (Session.EditingInstance is null || Tools.CurrentTool is not MeshEditor.MeshTool) )
		{
			Session.EditingInstance = null;
			UpdatePrefabBar();
		}

		if ( _contextSource is null ) return;
		if ( !_contextSource.IsValid() || !SceneEditorSession.All.Contains( _contextSource.Session ) )
		{
			ClearContext();
			return;
		}

		using var scope = Gizmo.Scope( "Prefab Context" );
		Gizmo.Draw.Color = Color.White.WithAlpha( 0.22f );
		foreach ( var (model, transform) in _surroundings )
			if ( model.IsValid() ) Gizmo.Draw.Model( model, transform );
	}
}
