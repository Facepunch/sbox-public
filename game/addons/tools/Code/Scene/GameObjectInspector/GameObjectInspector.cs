using Sandbox;
using Sandbox.Diagnostics;
using Sandbox.UI;

namespace Editor.Inspectors;

[Inspector( typeof( GameObject ) )]
[Inspector( typeof( PrefabScene ) )]
public class GameObjectInspector : InspectorWidget
{
	ComponentListWidget componentList;
	ComponentSheet transformSheet;
	InspectorFilterBar filterBar;
	ScrollArea scroller;

	public GameObjectInspector( SerializedObject so ) : base( so )
	{
		SerializedObject.OnPropertyStartEdit += PropertyStartEdit;
		SerializedObject.OnPropertyChanged += PropertyChanged;
		SerializedObject.OnPropertyFinishEdit += PropertyFinishEdit;

		Layout = Layout.Column();
		RebuildUI();
	}

	private void RebuildUI()
	{
		Layout.Clear( true );

		Layout.Add( new GameObjectHeader( this, SerializedObject ) );

		filterBar = Layout.Add( new InspectorFilterBar() );
		filterBar.AddButton.MouseLeftPress = () => AddComponentDialog( filterBar.AddButton );

		BuildComponentList();
		filterBar.OnChanged = UpdateShown;

		componentList.Rebuilt = ComponentsChanged;
		ComponentsChanged();
	}

	static Component wanted;
	static RealTimeSince sinceWanted;

	/// <summary>
	/// Show only this component, once its object is what's being inspected.
	/// </summary>
	internal static void Show( Component component )
	{
		wanted = component;
		sinceWanted = 0;
	}

	void ShowWanted()
	{
		if ( wanted is null ) return;

		var sheet = componentList.Sheets.FirstOrDefault( x => x.Component == wanted ).Sheet;
		if ( sheet is null && sinceWanted < 1 ) return;

		wanted = null;
		if ( sheet is not null ) filterBar.Pick( sheet );
	}

	void ComponentsChanged()
	{
		var sheets = componentList.Sheets.Select( x => x.Sheet );
		filterBar.SetComponents( transformSheet.IsValid() ? sheets.Prepend( transformSheet ) : sheets );
		UpdateShown();
	}

	/// <summary>
	/// Show the components that have been picked and match what's being searched for.
	/// </summary>
	void UpdateShown()
	{
		// Not the whole inspector: that hides what's being typed in, which takes the focus off it
		using var _ = SuspendUpdates.For( scroller );

		var search = filterBar.Search;
		bool IsShown( ComponentSheet sheet ) => filterBar.Shows( sheet ) && (search.Length == 0 || sheet.Matches( search ));

		if ( transformSheet.IsValid() )
		{
			transformSheet.Visible = IsShown( transformSheet );
		}

		foreach ( var (_, sheet) in componentList.Sheets )
		{
			var shown = IsShown( sheet );
			sheet.Visible = shown;
			if ( shown ) sheet.Search = search;
		}
	}

	IDisposable undoScope;

	void PropertyStartEdit( SerializedProperty property )
	{
		var propertyDisplayName = property.Parent.ParentProperty is null
			? property.Name
			: $"{property.Parent.ParentProperty.Name}.{property.Name}";
		var undoName = $"Edit {propertyDisplayName} on {SerializedObject.GetProperty( nameof( GameObject.Name ) ).GetValue<string>()}";

		var gameObjects = SerializedObject.Targets.OfType<GameObject>();

		var session = SceneEditorSession.Resolve( gameObjects.FirstOrDefault() );
		using var scene = session.Scene.Push();
		undoScope = session.UndoScope( undoName ).WithGameObjectChanges( gameObjects, GameObjectUndoFlags.Properties ).Push();

		property.DispatchPreEdited();
	}

	void PropertyChanged( SerializedProperty property )
	{
		property.DispatchEdited();
	}

	void PropertyFinishEdit( SerializedProperty property )
	{
		property.DispatchEdited();

		undoScope?.Dispose();
		undoScope = null;
	}

	void BuildComponentList()
	{
		scroller = Layout.Add( new ScrollArea( this ) );
		scroller.Canvas = new Widget( scroller );
		scroller.Canvas.HorizontalSizeMode = SizeMode.Flexible;
		scroller.Canvas.Layout = Layout.Column();

		//
		// GameObject Transform component
		//
		if ( SerializedObject.GetProperty( nameof( GameObject.Transform ) ).TryGetAsObject( out var transform ) )
		{
			var transformWidget = new ComponentSheet( Guid.Empty, transform );
			transformWidget.Header.Title = "Transform";
			transformWidget.Header.Color = InspectorHeader.HeaderColor;
			transformWidget.Header.IsDraggable = false;
			transformSheet = scroller.Canvas.Layout.Add( transformWidget );
		}

		componentList = new ComponentListWidget( SerializedObject );

		scroller.Canvas.Layout.Add( componentList );

		scroller.Canvas.Layout.AddStretchCell( 1 );
	}

	/// <summary>
	/// Pop up a window to add a component to this entity
	/// </summary>
	public void AddComponentDialog( Widget source )
	{
		var s = new ComponentTypeSelector( this );
		s.OnSelect += ( t ) => AddComponent( t );
		s.FixedWidth = 260;
		s.OpenAt( source.ScreenRect.BottomRight - new Vector2( 260, 0 ), animateOffset: new Vector2( 0, -4 ) );
	}

	private void AddComponent( TypeDescription componentType )
	{
		var gameObjects = SerializedObject.Targets.OfType<GameObject>();

		var session = SceneEditorSession.Resolve( gameObjects.FirstOrDefault() );
		using var scene = session.Scene.Push();
		using ( session.UndoScope( "Add Component(s)" ).WithComponentCreations().Push() )
		{
			foreach ( var go in gameObjects )
			{
				go.Components.Create( componentType );
			}
		}
	}

	private void PasteComponent()
	{
		foreach ( var go in SerializedObject.Targets.OfType<GameObject>() )
		{
			go.PasteComponent();
		}
	}

	protected override void OnContextMenu( ContextMenuEvent e )
	{
		if ( SceneEditor.HasComponentInClipboard() )
		{
			var menu = new ContextMenu( this );
			menu.AddOption( "Paste Component As New", action: PasteComponent );
			menu.OpenAtCursor( false );
			e.Accepted = true;
			return;
		}

		base.OnContextMenu( e );
	}

	[EditorEvent.Frame]
	public void Frame()
	{
		componentList?.Frame();
		if ( componentList is not null ) ShowWanted();
	}
}
