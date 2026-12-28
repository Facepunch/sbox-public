using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

[StyleSheet.Inline( "shadergraph-choice", """
	.shadergraph-choice { height: 19px; min-width: 144px; flex-grow: 1; align-items: center; padding: 0 5px;
		border-radius: 3px; background-color: #1c1e22; cursor: pointer; pointer-events: all; font-size: 11px; }
	.shadergraph-choice:hover { outline: 1px solid #82baff; }
	.shadergraph-choice > * { pointer-events: none; white-space: nowrap; }
	.shadergraph-choice > .key { color: #b6bdc9; width: 82px; }
	.shadergraph-choice > .value { flex-grow: 1; text-overflow: ellipsis; }
	.shadergraph-choice > iconpanel { color: #b6bdc9; font-size: 14px; }
	""" )]
internal sealed class NodeChoice : Panel
{
	private readonly GraphPage page;
	private readonly GraphNode node;
	private readonly ShaderChoice choice;
	private readonly UI.Label value;

	internal NodeChoice( GraphPage page, GraphNode node, ShaderChoice choice, bool showLabel )
	{
		this.page = page;
		this.node = node;
		this.choice = choice;
		AddClass( "shadergraph-choice" );
		Tooltip = choice.Description;
		if ( showLabel )
		{
			Style.MinWidth = 164;
			Add.Label( choice.Label, "key" );
		}
		value = Add.Label( "", "value" );
		AddChild( new Chevron { ElementName = "iconpanel" } );
		Refresh();
	}

	// NodePanel snaps rows to the grid after flex layout. Keep both insets equal.
	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );
		rect.Width = Parent.Box.Rect.Width - 2 * (rect.Left - Parent.Box.Rect.Left);
	}

	private sealed class Chevron() : IconPanel( "expand_more" )
	{
		public override void OnLayout( ref Rect rect )
		{
			base.OnLayout( ref rect );
			rect.Position = rect.Position.WithX( Parent.Box.Rect.Right - rect.Width - 5 * ScaleToScreen );
		}
	}

	internal void Refresh()
	{
		var index = node.SelectedIndex( choice );
		value.Text = index < 0 ? "Choose\u2026" : choice.Labels[index].Name;
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button == "mouseleft" ) e.StopPropagation();
	}

	protected override void OnDoubleClick( MousePanelEvent e ) => e.StopPropagation();

	protected override void OnClick( MousePanelEvent e )
	{
		e.StopPropagation();
		var popup = new GraphPopup( this, 184 );
		popup.Style.MinWidth = popup.AnchorRect.Value.Width * ScaleFromScreen;
		// Use the editor's dropdown rows without scaling the hit targets on the first frame.
		popup.AddClass( "popup-panel flat-top dropdown" );
		popup.PseudoClass &= ~PseudoClass.Intro;
		var selected = node.SelectedIndex( choice );
		for ( int i = 0; i < choice.Labels.Length; ++i )
		{
			int index = i;
			var option = choice.Labels[i];
			var row = (UI.Button)popup.AddOption( option.Name, option.Icon, () => page.SetChoice( node, choice, index ) );
			row.Style.ColumnGap = 6;
			if ( index == selected )
			{
				row.Active = true;
				var check = row.Add.Icon( "check" );
				check.Style.FontSize = 14;
				check.Style.MarginLeft = Length.Auto;
			}
			row.Tooltip = option.Description;
		}
	}
}
