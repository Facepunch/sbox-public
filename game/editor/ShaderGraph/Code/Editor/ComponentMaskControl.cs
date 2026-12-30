using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

[StyleSheet.Inline( "shadergraph-mask", """
	.shadergraph-mask { flex-grow: 1; min-width: 148px; gap: 2px; height: 19px; }
	.shadergraph-mask > .button { flex-grow: 1; flex-basis: 0; justify-content: center; align-items: center;
		height: 100%; min-height: 0; padding: 0; border-radius: 3px; background-color: #1c1e22;
		font-size: 11px; font-weight: 600; color: #b6bdc9; cursor: pointer; pointer-events: all; }
	.shadergraph-mask > .button.active { background-color: #316edb; color: white; }
	.shadergraph-mask > .button:hover { outline: 1px solid #82baff; }
	""" )]
internal sealed class ComponentMaskControl : Panel
{
	private int mask;

	internal ComponentMaskControl( GraphPage page, GraphNode node )
	{
		AddClass( "shadergraph-mask" );
		for ( int i = 0; i < 4; i++ )
		{
			var bit = 1 << i;
			AddChild( new UI.Button( "XYZW"[i].ToString(), () =>
			{
				var next = mask ^ bit;
				if ( next != 0 ) page.SetChoice( node, ChannelNodes.Mask, next - 1 );
			} ) );
		}
		Refresh( node );
	}

	internal void Refresh( GraphNode node )
	{
		mask = node.SelectedIndex( ChannelNodes.Mask ) + 1;
		for ( int i = 0; i < 4; i++ )
		{
			var button = (UI.Button)GetChild( i );
			var bit = 1 << i;
			button.Active = (mask & bit) != 0;
			button.Tooltip = mask == bit ? "Keep at least one channel selected." : $"Toggle {button.Text} ({"RGBA"[i]})";
		}
	}

	protected override void OnMouseDown( MousePanelEvent e ) => e.StopPropagation();
	protected override void OnDoubleClick( MousePanelEvent e ) => e.StopPropagation();
}
