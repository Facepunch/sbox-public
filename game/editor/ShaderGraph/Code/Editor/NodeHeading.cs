using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>The operation stays identifiable even when the graph author names a node for its purpose.</summary>
[StyleSheet.Inline( "shadergraph-node-heading", """
	.node-heading { align-items: center; gap: 8px; margin: 12px 0 8px; height: 26px; }
	.node-heading .kind { flex-shrink: 0; align-items: center; gap: 4px; max-width: 40%; border-radius: 4px; padding: 3px 6px; color: white; font-size: 11px; }
	.node-heading .kind iconpanel { font-size: 14px; }
	.node-heading .label { white-space: nowrap; text-overflow: ellipsis; }
	.node-heading .caption { flex-shrink: 1; min-width: 0; font-size: 13px; font-weight: 600; cursor: text; }
	.node-heading .caption:hover { text-decoration: underline; }
	.node-heading .textentry { flex-grow: 1; min-width: 0; }
	""" )]
internal sealed class NodeHeading : Panel
{
	private readonly GraphPage page;
	private readonly GraphNode node;
	private readonly UI.Label caption;
	private readonly Panel badge;
	private readonly string operation;
	private UI.Label kind;

	internal NodeHeading( GraphPage page, GraphNode node, NodeDefinition type )
	{
		this.page = page;
		this.node = node;
		AddClass( "node-heading" );
		var title = NodeView.Describe( node, type, page.Document );
		operation = NodeView.OperationName( node, type );

		badge = Add.Panel( "kind" );
		badge.Style.BackgroundColor = NodeView.Accent( node, type );
		badge.Add.Icon( title.Icon );
		badge.OnTooltip = panel => GraphTooltip.Show( panel, operation, title.Description );

		caption = Add.Label( null, "caption" );
		caption.Selectable = false;
		caption.OnTooltip = panel => GraphTooltip.Show( panel, caption.Text, "Double-click or press F2 to rename. Clear to restore automatic naming." );
		caption.AddEventListener( "ondoubleclick", BeginRename );
		SetTitle( title.Name );
	}

	internal void RefreshGroup( GraphNode group )
	{
		if ( !node.IsInstanceOf( group ) ) return;
		var info = NodeView.Describe( node, null, page.Document );
		badge.OnTooltip = panel => GraphTooltip.Show( panel, operation, info.Description );
		SetTitle( info.Name );
	}

	internal void SetTitle( string title )
	{
		if ( title != operation ) kind ??= badge.Add.Label( operation );
		if ( kind != null ) kind.Style.Display = title == operation ? DisplayMode.None : DisplayMode.Flex;
		caption.Text = title;
	}

	internal void BeginRename()
	{
		if ( !caption.IsVisible ) return;
		var entry = AddChild<InspectorText>();
		SetChildIndex( entry, GetChildIndex( caption ) + 1 );
		caption.Style.Display = DisplayMode.None;
		entry.Text = caption.Text;
		entry.Placeholder = "Automatic";
		entry.OnTextEdited = value => page.Run( () => page.Edit( "Rename Node",
			() => page.Document.SetTitle( node, value ), node.Id, "Title", layoutOnly: true ) );
		entry.AddEventListener( "onblur", () =>
		{
			caption.Style.Display = null;
			entry.Delete( true );
		} );
		entry.Focus();
		entry.SelectAll();
	}
}
