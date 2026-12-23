using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>Browse the skeleton or search all bones by name.</summary>
internal static class BonePicker
{
	public static void Open( Panel owner, IReadOnlyList<(string Name, int ParentIndex)> bones, string current, Action<string> picked )
	{
		var popup = new AnimationPopup( owner, 360 );
		popup.Style.Height = 340;
		popup.Style.Padding = 4;
		var search = popup.AddChild( new UI.TextEntry { Icon = "search", Placeholder = "Search bones…" } );
		var tree = popup.AddChild<UI.TreeView<int>>();
		tree.Style.FlexGrow = 1;

		var indices = Enumerable.Range( 0, bones.Count );
		var children = indices.ToLookup( i => bones[i].ParentIndex );
		var selected = indices.FirstOrDefault( i => string.Equals( current, bones[i].Name, StringComparison.OrdinalIgnoreCase ), -1 );
		tree.OnRow = ( row, index ) =>
		{
			row.Text = index < 0 ? "None" : bones[index].Name;
			row.IconName = index == selected ? "check" : index < 0 ? "clear" : "device_hub";
		};

		void Pick( int index )
		{
			popup.Delete();
			picked( index < 0 ? "" : bones[index].Name );
		}

		void Filter( string text )
		{
			var all = string.IsNullOrWhiteSpace( text );
			tree.GetChildren = all ? i => i < 0 ? [] : children[i] : null;
			tree.Roots = all ? children[-1].Prepend( -1 ) : indices.Where( i => bones[i].Name.Contains( text, StringComparison.OrdinalIgnoreCase ) ).ToArray();
			if ( all )
				foreach ( var root in children[-1] ) tree.Open( root, recursive: true );
		}

		Filter( "" );
		tree.ScrollTo( selected );
		tree.OnSelect = Pick;
		search.OnTextEdited = Filter;
		search.AddEventListener( "onsubmit", () =>
		{
			if ( tree.Roots.Any() ) Pick( tree.Roots.First() );
		} );
		search.Focus();
	}
}
