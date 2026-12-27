using Editor.Graphs;
using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using GroupPin = Editor.ShaderGraph.GraphDocument.GroupPin;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

public sealed partial class ShaderGraphWindow
{
	private static void GroupProperties( UI.Form form, NodeHeading heading, GraphPage page, GraphNode group )
	{
		var document = page.Document;
		var boundary = document.Boundary( group.Id );
		form.StyleSheet.AddInline( """
			.group-action.button { margin-left: auto; flex-shrink: 0; padding: 0 8px; font-size: 11px; font-weight: 500; text-transform: none; letter-spacing: 0; }
			""", "shadergraph-group-actions" );
		if ( group.Id != page.Level )
			HeaderButton( heading, "Edit Group", "folder_open", () => page.Enter( group.Id ) )
				.Tooltip = "Edit the nodes inside this group (Alt+Down).";

		AddDescription( form, () => group.GroupDescription ?? "",
			value => page.Run( () => page.Edit( "Edit Group Description", () => document.SetGroupDescription( group, value ), group.Id, nameof( GraphNode.GroupDescription ), layoutOnly: true ) ),
			"Shown when hovering over this group and its shared instances." );
		Repairs( form, page, group );
		AddPins( false );
		AddPins( true );

		static UI.Button HeaderButton( UI.Panel header, string text, string icon, Action click ) =>
			header.AddChild( new UI.Button( text, icon, "flatbutton group-action", click ) );

		void AddPins( bool output )
		{
			var kind = output ? "Output" : "Input";
			// Only check for a first match until the user opens the picker.
			var available = boundary.Choices().Where( p => p.Output == output );
			form.AddHeader( kind + "s", output ? "output" : "input" );
			var header = form.Children.Last();
			var add = HeaderButton( header, $"Add {kind}", "add", () => PickGroupPin( header, page, group.Id, available, kind ) );
			add.Disabled = !available.Any();
			add.Tooltip = output ? "Choose a node output to show on this group." : "Choose an unconnected node input to control from outside the group.";

			foreach ( var pin in output ? boundary.OutputPins : boundary.InputPins )
			{
				var node = document.FindNode( pin.Node );
				var socket = node.GroupPortLabel( document.Describe( node ), pin.Port, output );
				var label = pin.AdditionalInputs is {} others ? $"{others.Length + 1} targets" : socket;
				var name = AddRow( form, EditorTypeLibrary.CreateProperty( label, () => pin.Label,
					value => page.EditPin( group.Id, new( pin.Node, pin.Port, output, value ) ),
					[new DescriptionAttribute( $"{pin.Description} Enter a group pin name or clear it to restore the automatic label." )] ) );
				var actions = name.Parent.AddChild<UI.Toolbar>();
				actions.Style.Padding = 0;
				var change = actions.AddButton( "", "swap_horiz", () => PickGroupPin( actions, page, group.Id, available, kind, pin ) );
				change.Disabled = add.Disabled;
				change.Tooltip = pin.AdditionalInputs == null
					? $"Choose a different socket for {pin.Label}. Keep the external wires."
					: $"Replace {socket}. The other branches of {pin.Label} stay connected.";
				var remove = actions.AddButton( "", "remove", () => page.EditPin( group.Id, new( pin.Node, pin.Port, output ), false ) );
				remove.Disabled = boundary.Connected( pin.Node, pin.Port, output );
				remove.Tooltip = remove.Disabled ? "Disconnect this pin before removing it." : "Remove this pin and keep the child node.";
			}
		}
	}

	private static void PickGroupPin( UI.Panel anchor, GraphPage page, string group,
		IEnumerable<GraphNode.GroupPort> available, string kind, GroupPin? previous = null )
	{
		var choices = new List<GraphSearch.Result>();
		foreach ( var pin in available )
		{
			var node = page.Document.FindNode( pin.Node );
			var type = page.Document.Describe( node );
			var title = NodeView.Describe( node, type, page.Document );
			var socket = pin.Name ?? type.PortLabel( pin.Port, pin.Output );
			choices.Add( new( title.Name, title.Icon, socket, type.PortDescription( pin.Port, pin.Output ), () =>
			{
				if ( !anchor.IsValid || !page.IsOpen ) return;
				if ( previous is {} old ) page.ChangePin( group, old.Node, old.Port, pin );
				else page.EditPin( group, pin );
			} ) );
		}

		if ( choices.Count == 0 ) return;
		var popup = new GraphPopup( anchor, 308, alignRight: true );
		_ = new GraphSearch( popup, $"Choose an {kind.ToLowerInvariant()} socket", (query, _) =>
			choices.Where( c => c.Title.Contains( query, StringComparison.OrdinalIgnoreCase ) || c.Detail.Contains( query, StringComparison.OrdinalIgnoreCase ) ) );
	}
}
