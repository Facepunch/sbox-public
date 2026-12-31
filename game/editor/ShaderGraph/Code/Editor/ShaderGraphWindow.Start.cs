using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.IO;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

public sealed partial class ShaderGraphWindow
{
	private Panel start;

	private Panel ShowStart()
	{
		// Keep the canvas laid out behind the start page so the first graph frames correctly.
		var panel = workspace.Add.Panel( "graph-start" );
		panel.StyleSheet.AddInline( """
			.graph-start { position: absolute; width: 100%; height: 100%; background-color: #151819; align-items: center; justify-content: center; overflow: scroll; }
			.graph-start .content { width: 620px; max-width: 100%; padding: 20px; flex-direction: column; }
			.graph-start .title { font-size: 24px; font-weight: 600; margin: 0 8px 18px; }
			.graph-start .choices { gap: 36px; }
			.graph-start .actions { flex-direction: column; flex-grow: 1; flex-basis: 0; min-width: 0; gap: 3px; }
			.graph-start .heading { color: #bfc7c9; font-weight: 600; margin: 0 8px 6px; }
			.graph-start .recent { margin-top: 20px; }
			.graph-start .button { height: 30px; justify-content: flex-start; gap: 6px; padding: 0 8px; }
			.graph-start .button.flatbutton { font-size: 12px; font-weight: 500; text-transform: none; letter-spacing: 0; border-color: transparent; }
			.graph-start .button-right-column { min-width: 0; flex-shrink: 1; overflow: hidden; }
			.graph-start .button .button-text { white-space: nowrap; text-overflow: ellipsis; }
			.graph-start .button .icon { flex-shrink: 0; }
			""", "shadergraph-start" );
		var content = panel.Add.Panel( "content" );
		content.Add.Label( "ShaderGraph", "title" );
		var choices = content.Add.Panel( "choices" );
		var actions = choices.Add.Panel( "actions" );
		actions.Add.Label( "Get started", "heading" );
		actions.AddChild( new UI.Button( "Open Graph...", "folder_open", "primarybutton", PickGraph ) ).Tooltip = "Open a shader graph or function (Ctrl+O).";
		ActionButton( actions, "New Surface Graph...", "layers", NewSurface, "Create a lit or unlit material (Ctrl+N)." );
		ActionButton( actions, "New Sky Graph...", "wb_twilight", NewSky, "Create a sky material for a 2D Skybox." );
		ActionButton( actions, "New Post-Process Graph...", "filter", NewPostProcess, "Create an effect that processes the camera image." );
		ActionButton( actions, "New Function...", "functions", NewFunction, "Create reusable logic with named inputs and outputs." );

		var templates = choices.Add.Panel( "actions" );
		templates.Add.Label( "New from template", "heading" );
		foreach ( var name in GraphTemplates.Names )
			ActionButton( templates, name + "...", "dashboard", () => NewTemplate( name ), name switch
			{
				"Line" => "Create a textured material that follows the Line Renderer's color and alpha gradient.",
				"Sprite" => "Create a tinted material for a textured quad or sprite sheet. Sprite Renderer uses its own shader.",
				_ => $"Create an editable {name} graph."
			} );

		var recent = RecentFiles;
		if ( recent.Count > 0 ) content.Add.Label( "Recent files", "heading recent" );
		foreach ( var path in recent.Take( 4 ) )
		{
			var icon = path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) ? "functions" : "account_tree";
			ActionButton( content, path, icon, () => _ = OpenGraph( path ), path );
		}
		return panel;

		static void ActionButton( Panel parent, string title, string icon, Action click, string help ) =>
			parent.AddChild( new UI.Button( title, icon, "flatbutton", click ) ).Tooltip = help;
	}

	private void DropGraphs( PanelEvent e )
	{
		if ( e is not DropEvent { Files.Count: > 0 } drop || !drop.Files.All( GraphAssets.IsGraphFile ) ) return;
		drop.Action = UI.DropAction.Copy;
		drop.StopPropagation();
		if ( !drop.IsDrop ) return;

		// Only the final file should take focus and prepare a preview.
		var request = ++selectionRequest;
		for ( int i = 0; i < drop.Files.Count; i++ )
			_ = OpenDocument( drop.Files[i], null, false, i == drop.Files.Count - 1 ? request : null );
	}
}
