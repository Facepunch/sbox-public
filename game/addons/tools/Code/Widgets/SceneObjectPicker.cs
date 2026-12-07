using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelOption = Sandbox.UI.Option;

namespace Editor;

/// <summary>
/// Picks a GameObject or a component of the requested type from a scene hierarchy.
/// </summary>
public sealed class SceneObjectPicker : PickerDialog
{
	sealed class Node( Node parent, IValid target, string name )
	{
		internal readonly Node Parent = parent;
		internal readonly IValid Target = target;
		internal readonly string Name = name;
		internal readonly List<Node> Children = [];
		internal Node[] Matches;
	}

	readonly List<Node> roots = [];
	readonly Sandbox.UI.TreeView<Node> tree;
	readonly Sandbox.UI.Label empty;
	readonly PanelButton choose;
	readonly Type targetType;
	readonly Action<object> onSelect;
	Node[] previousOpen;
	Node previousSelection;

	/// <summary>
	/// Opens a searchable tree and reveals the currently assigned target, if supplied.
	/// </summary>
	public SceneObjectPicker( Panel parent, Scene scene, Type targetType, Action<object> onSelect, object current = null ) : base( parent, $"Choose {targetType.Name}" )
	{
		this.targetType = targetType;
		this.onSelect = onSelect;
		tree = Dialog.AddChild<Sandbox.UI.TreeView<Node>>();
		tree.AddClass( "picker-results" );
		tree.GetChildren = node => node.Matches is null ? node.Children : node.Matches;
		tree.GetParent = node => node.Parent;
		tree.OnRow = ( row, node ) =>
		{
			row.Text = node.Name;
			row.IconName = node.Target is Component ? "extension" : "view_in_ar";
		};
		tree.OnActivate = Activate;
		tree.ExpandOnDoubleClick = false;
		empty = Dialog.Add.Label( "No matches", "picker-empty" );
		var footer = Dialog.Add.Panel( "picker-footer" );
		choose = footer.AddChild( new PanelButton( "Choose", () => Activate( Selected ) ) );
		choose.Disabled = true;
		tree.OnSelectionChanged = () => choose.Disabled = !CanChoose( Selected );

		Node initial = null;
		foreach ( var go in scene.Children )
		{
			if ( BuildNode( go, null, current, ref initial ) is { } node ) roots.Add( node );
		}
		tree.Roots = roots;
		SetEmpty( roots.Count == 0 );
		if ( roots.Count == 1 ) tree.Open( roots[0] );
		if ( initial is not null ) tree.Select( initial );
	}

	Node Selected => tree.Selection.Count == 1 ? tree.Selection.First() : null;

	bool CanChoose( Node node ) => node?.Target.IsValid() == true && targetType.IsInstanceOfType( node.Target );

	Node BuildNode( GameObject go, Node parent, object current, ref Node initial )
	{
		if ( (go.Flags & (GameObjectFlags.Hidden | GameObjectFlags.EditorOnly)) != 0 ) return null;
		var node = new Node( parent, go, go.Name );
		if ( targetType != typeof( GameObject ) )
		{
			foreach ( var component in go.Components.GetAll( FindMode.EverythingInSelf ) )
			{
				if ( !targetType.IsInstanceOfType( component ) ) continue;
				var name = component.GetType().Name;
				var index = node.Children.Count( child => child.Target.GetType() == component.GetType() ) + 1;
				var item = new Node( node, component, index == 1 ? name : $"{name} ({index})" );
				node.Children.Add( item );
				if ( ReferenceEquals( component, current ) ) initial = item;
			}
		}
		foreach ( var child in go.Children )
		{
			if ( BuildNode( child, node, current, ref initial ) is { } branch ) node.Children.Add( branch );
		}
		if ( targetType != typeof( GameObject ) && node.Children.Count == 0 ) return null;
		if ( ReferenceEquals( go, current ) ) initial = node;
		return node;
	}

	void Activate( Node node )
	{
		if ( !CanChoose( node ) )
		{
			if ( node is not null ) tree.Toggle( node );
			return;
		}
		Delete( true );
		onSelect( node.Target );
	}

	protected override void Filter( string query )
	{
		query = query.Trim();
		if ( query.Length == 0 && previousOpen is null ) return;

		if ( previousOpen is null )
		{
			previousOpen = tree.OpenItems.ToArray();
			previousSelection = Selected;
		}
		foreach ( var node in tree.OpenItems.ToArray() ) tree.Close( node );
		tree.ClearSelection();
		tree.ScrollOffset = Vector2.Zero;
		Node first = null;

		bool Match( Node node, bool parentMatches )
		{
			bool matches = parentMatches || node.Name.Contains( query, StringComparison.OrdinalIgnoreCase );
			if ( matches && first is null && CanChoose( node ) ) first = node;
			if ( query.Length == 0 )
			{
				node.Matches = null;
				foreach ( var child in node.Children ) Match( child, true );
				return true;
			}
			node.Matches = node.Children.Where( child => Match( child, matches ) ).ToArray();
			if ( node.Matches.Length > 0 ) tree.Open( node );
			return matches || node.Matches.Length > 0;
		}

		var visible = roots.Where( node => Match( node, false ) ).ToArray();
		tree.Roots = visible;
		SetEmpty( visible.Length == 0 );
		if ( query.Length == 0 )
		{
			foreach ( var node in previousOpen ) tree.Open( node );
			previousOpen = null;
			first = previousSelection;
		}
		if ( first is not null ) tree.Select( first );
		else tree.Rebuild();
	}

	void SetEmpty( bool isEmpty )
	{
		empty.Style.Display = isEmpty ? DisplayMode.Flex : DisplayMode.None;
		tree.Style.Display = isEmpty ? DisplayMode.None : DisplayMode.Flex;
	}

	protected override bool HandleSearchKey( ButtonEvent e )
	{
		if ( e.Button is "down" or "up" )
		{
			tree.MoveCursor( e.Button == "down" ? 1 : -1 );
			return true;
		}
		if ( e.Button is "enter" or "pad_enter" )
		{
			Activate( Selected );
			return true;
		}
		return false;
	}

	/// <summary>
	/// Picks a type that the scene hierarchy can supply, using the virtualized option list.
	/// </summary>
	public static SearchPicker ChooseType( Panel parent, string title, Action<Type> onSelect )
	{
		var choices = Game.TypeLibrary.GetTypes<Component>()
			.Where( x => !x.TargetType.ContainsGenericParameters && !x.HasAttribute<HideAttribute>() && !x.HasAttribute<ObsoleteAttribute>() )
			.Select( x => new PanelOption( x.Title.AutoLocalize(), x.Icon ?? "extension", x.TargetType ) { Subtitle = x.Namespace ?? x.Name, Tooltip = x.FullName } )
			.OrderBy( x => x.Title, StringComparer.OrdinalIgnoreCase )
			.ThenByDescending( x => ((Type)x.Value).Name.Equals( x.Title.Replace( " ", "" ), StringComparison.OrdinalIgnoreCase ) )
			.ThenBy( x => x.Tooltip, StringComparer.OrdinalIgnoreCase )
			.Prepend( new PanelOption( "GameObject", "view_in_ar", typeof( GameObject ) ) { Subtitle = "Sandbox", Tooltip = typeof( GameObject ).FullName } );
		return new SearchPicker( parent, title, choices, option => onSelect( (Type)option.Value ) );
	}
}
