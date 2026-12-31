using Editor.Graphs;
using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Linq;

namespace Editor.ShaderGraph;

internal sealed partial class GraphPage
{
	// These panels project the group's public sockets. They never enter the asset, the
	// selection, or the compiler. Both sides of the group address the same child ports.
	private NodeItem groupInput, groupOutput;
	private bool interfacePending;

	// Coalesce changes in a layout pass. Reading the bounds in the edit handler would
	// use the previous title or value and leave a widened node under Group Output.
	internal void InvalidateInterface()
	{
		if ( groupInput == null || interfacePending ) return;
		interfacePending = true;
		view.RequestLayout();
	}

	private sealed class InterfaceSocket( NodeItem node, bool output, ShaderSocket child ) :
		GraphSocket( node, output, (child?.TypeName, child?.Tint ?? Color.White) )
	{
		public ShaderSocket Child { get; } = child;
	}

	private void ShowInterface( GraphDocument.GroupBoundary group )
	{
		if ( groupInput != null ) view.RemoveNodes( node => node == groupInput || node == groupOutput );
		groupInput = PanelFor( "Group Input", "input" );
		groupOutput = PanelFor( "Group Output", "output" );

		var inputs = group.InputPins.ToArray();
		var results = group.OutputPins.ToArray();
		foreach ( var pin in inputs )
		{
			if ( !inputSockets.TryGetValue( (pin.Node, pin.Port), out var child ) ) continue;
			var socket = Socket( groupInput, true, pin.Label, pin.Description, child );
			view.SetConnection( child, socket );
			if ( pin.AdditionalInputs == null ) continue;
			foreach ( var target in pin.AdditionalInputs )
				if ( inputSockets.TryGetValue( (target.Node, target.Port), out var branch ) )
					view.SetConnection( branch, socket );
		}
		foreach ( var pin in results )
			if ( outputs.TryGetValue( (pin.Node, pin.Port), out var child ) )
				view.SetConnection( Socket( groupOutput, false, pin.Label, pin.Description, child ), child );

		Socket( groupInput, true, "Add Input", "Drag to an unconnected input to expose it on the group." );
		Socket( groupOutput, false, "Add Output", "Drag a node output here to expose it on the group." );
		// Use conservative bounds until the new panels have measured their labels.
		PlaceInterface();
		interfacePending = true;

		NodeItem PanelFor( string name, string icon )
		{
			var item = new NodeItem( name, icon, Color.FromBytes( 53, 103, 91 ) ) { Selectable = false };
			view.AddNode( item, Vector2.Zero );
			item.Panel.OnTooltip = panel => GraphTooltip.Show( panel, name, "Select to edit this group's pins in Properties." );
			item.Panel.AddEventListener( "onclick", () => view.Select( null ) );
			return item;
		}

		InterfaceSocket Socket( NodeItem item, bool output, string title, string help, ShaderSocket child = null )
		{
			var socket = new InterfaceSocket( item, output, child ) { Tooltip = help };
			var handle = new SocketPanel( socket )
			{
				Tooltip = null,
				OnTooltip = panel => GraphTooltip.Show( panel, title, help, socket.TypeName, color: socket.Tint.Hex )
			};
			var movable = child != null && (output ? inputs.Length : results.Length) > 1;
			var label = item.Panel.AddSocket( handle, title, movable ? MovePort : null );
			label.OnTooltip = handle.OnTooltip;
			if ( child == null )
			{
				handle.Style.BackgroundColor = Color.Transparent;
				handle.Style.BorderColor = label.Style.FontColor = Color.FromBytes( 144, 219, 192 );
			}
			return socket;
		}
	}

	// Once the children have measured, only the two side panels need new origins.
	// Finish them in this pass so the wires and labels agree on the first paint.
	private void LayoutInterface()
	{
		if ( !interfacePending || groupInput.Panel.Box.Rect.Width <= 0 ) return;
		interfacePending = false;
		PlaceInterface();
		var origin = view.Content.Box.Rect.Position;
		groupInput.Panel.FinalLayout( origin );
		groupOutput.Panel.FinalLayout( origin );
	}

	private void PlaceInterface()
	{
		const float gap = 72;
		var min = new Vector2( float.MaxValue );
		var max = new Vector2( float.MinValue );
		foreach ( var node in nodes.Values )
		{
			min = Vector2.Min( min, node.Position );
			max = Vector2.Max( max, node.Position.WithX( node.PlacementBounds.Right ) );
		}
		if ( nodes.Count == 0 )
		{
			min = default;
			max = new( GraphLayout.ColumnSpacing - gap, 0 );
		}
		var y = (min.y + max.y) * 0.5f;
		groupInput.Place( new Vector2( min.x - groupInput.PlacementBounds.Width - gap, y ) );
		groupOutput.Place( new Vector2( max.x + gap, y ) );
	}

	private bool CanConnectInterface( InterfaceSocket port, ShaderSocket child )
	{
		if ( port.IsOutput == child.IsOutput || child == port.Child ) return false;
		var boundary = document.Boundary( level );
		if ( !boundary.Choices().Any( p => p.Node == child.NodeId && p.Port == child.Port && p.Output == child.IsOutput ) )
			return false;

		// Moving a pin must also preserve the connections outside the group.
		if ( port.Child is not {} old ) return true;
		if ( port.IsOutput )
			return old.Model.Source( old.Port ) is not {} source ||
				document.ConnectionError( child.NodeId, child.Port, source.Node, source.Output ) == null;

		return boundary.Outputs.All( wire => wire.Source != old.NodeId || wire.Output != old.Port ||
			document.ConnectionError( wire.Target, wire.Input, child.NodeId, child.Port ) == null );
	}

	private void ConnectInterface( InterfaceSocket port, GraphSocket other )
	{
		if ( other is not ShaderSocket child || child == port.Child ) return;
		var pin = new GraphNode.GroupPort( child.NodeId, child.Port, child.IsOutput );
		if ( port.Child is {} old )
		{
			if ( pin.Output ) ChangePin( level, old.NodeId, old.Port, pin );
			else Run( () => Edit( "Connect Group Input", () =>
				document.ApplyBatch( d => d.LinkGroupInput( level, old.NodeId, old.Port, pin.Node, pin.Port ) ) ) );
			return;
		}
		if ( !document.Boundary( level ).Choices().Any( p => p.Node == pin.Node && p.Port == pin.Port && p.Output == pin.Output ) )
		{
			owner.Hint( "Choose a socket that is not already on the group. Disconnect internal inputs first." );
			return;
		}
		EditPin( level, pin );
	}

	internal void MovePort( GraphSocket source, GraphSocket target )
	{
		static ShaderSocket Socket( GraphSocket socket ) => socket is InterfaceSocket pin ? pin.Child : (ShaderSocket)socket;
		var from = Socket( source );
		var to = Socket( target );
		if ( source.Node is NodeView { Model.Kind: "FunctionResult" } )
		{
			Run( () => Edit( "Reorder Function Outputs", () =>
				document.History.SetOutputs( document, from.Model, from.Model.Returns.Move( from.Port, to.Port ) ), from.NodeId, "FunctionOutputs" ) );
			return;
		}
		if ( source.Node is NodeView { Model.IsMultiSwitch: true } )
		{
			Run( () => Edit( "Reorder Switch Inputs", () => from.Model.MoveSwitchRow( document, from.Port, to.Port ),
				from.NodeId, GraphNode.SwitchOrderField, layoutOnly: true ) );
			return;
		}

		var group = source is InterfaceSocket ? level : source.Node.NodeId;
		Run( () => Edit( "Reorder Group Pins", () => document.MoveGroupPort( group, from.IsOutput,
			(from.NodeId, from.Port), (to.NodeId, to.Port) ), group, GraphNode.GroupPortsField, layoutOnly: true ) );
	}

	internal void ChangePin( string group, string node, string port, GraphNode.GroupPort replacement ) =>
		Run( () => Edit( "Change Group Pin", () => document.ApplyBatch( d => d.ReplaceGroupPort( group, node, port, replacement ) ) ) );

	internal void EditPin( string group, GraphNode.GroupPort pin, bool visible = true ) =>
		Run( () => Edit( "Edit Group Pin", () => document.SetGroupPort( group, pin.Node, pin.Port, pin.Output, pin.Name, visible ),
			group, GraphNode.GroupPortsField, layoutOnly: true ) );
}
