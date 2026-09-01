using Sandbox.UI.Construct;
using PanelOption = Sandbox.UI.Option;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor.ModelDoc;

internal static class ModelDocBoneSelectDialog
{
	public static void SelectMany( Panel owner, Model model, string title, string description, Action<IReadOnlyList<string>> accepted )
	{
		var bones = model.Bones.AllBones.ToList();
		var dialog = new ModelDocDialog( owner, title );
		dialog.AddClass( "modeldoc-bone-select" );
		dialog.Body.Add.Label( description, "dialog-message" );

		var filter = dialog.Body.AddChild( new TextEntry { Placeholder = "Filter Bones", Icon = "search" } );
		var tree = dialog.Body.AddChild( new TreeView<BoneCollection.Bone>
		{
			Roots = bones.ToList(),
			GetChildren = _ => null,
			CanExpand = _ => false,
			OnRow = ( row, bone ) =>
			{
				row.Text = bone.Name;
				row.IconName = "polyline";
			}
		} );
		tree.AddClass( "bone-tree" );

		filter.OnTextEdited = text => tree.Roots = bones
			.Where( x => string.IsNullOrWhiteSpace( text ) || x.Name.Contains( text, StringComparison.OrdinalIgnoreCase ) )
			.ToList();

		dialog.AddCancel();
		dialog.AddButton( "Select", "check", () =>
		{
			var selected = bones.Where( x => tree.Selection.Contains( x ) ).Select( x => x.Name ).ToArray();
			if ( selected.Length > 0 )
				accepted( selected );
		}, isDefault: true );

		filter.Focus();
	}

	public static void SelectOne( Panel owner, Model model, string title, Action<string> accepted )
	{
		var options = model.Bones.AllBones.Select( x => new PanelOption( x.Name, "polyline", x.Name ) { Subtitle = x.Parent?.Name } );
		_ = new SearchPicker( owner, title, options, option => accepted( (string)option.Value ) );
	}
}
