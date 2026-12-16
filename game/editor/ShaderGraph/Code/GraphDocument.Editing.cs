using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	// Declarations can be consumed outside the current canvas, including by name
	// in a function. Keep the public interface, annotations and group structure.
	internal GraphNode[] UnusedNodes()
	{
		if ( outputs.Count == 0 ) return [];
		var live = new HashSet<GraphNode>();
		var pending = new Stack<GraphNode>();
		foreach ( var node in nodes )
			if ( node.IsOutput || node.Kind is "SubgraphInput" or "CommentNode" or GroupType ||
				node.Kind == null || Describe( node ) is not {} type || node.BindingName( type ) != null )
				pending.Push( node );

		while ( pending.TryPop( out var node ) )
		{
			if ( !live.Add( node ) ) continue;
			foreach ( var (_, wire) in node.Inputs )
				if ( wire.Node != null && byId.TryGetValue( wire.Node, out var source ) ) pending.Push( source );
			if ( node.ParameterSource is {} id && byId.TryGetValue( id, out var owner ) ) pending.Push( owner );
		}
		return nodes.Where( node => !live.Contains( node ) ).ToArray();
	}

	internal bool CanReplace( GraphNode node ) => node.Kind != null && !node.IsOutput && node.ParameterSource == null &&
		NodeCatalog.Find( node.Kind ) is { CanCreate: true, HasImage: false, Inputs.Length: > 0 } type && node.BindingName( type ) == null;

	// Match by name first. A renamed socket can inherit its old position only
	// when that position is free. Never silently discard a live connection.
	internal string[] ConnectedOutputs( GraphNode node ) =>
		OutputWires( node.Id ).Select( wire => wire.Output ).Distinct().ToArray();

	internal bool CanReplaceWith( GraphNode node, NodeDefinition type, string[] outputs )
	{
		if ( type.Name == node.Kind || !type.CanCreate || type.HasImage || type.Inputs.Length == 0 ) return false;
		var old = Describe( node );
		foreach ( var key in old.Inputs )
			if ( node.Source( key ) != null && Map( key, old.Inputs, type.Inputs ) == null ) return false;
		foreach ( var output in outputs )
			if ( Map( output, old.Outputs, type.Outputs ) == null ) return false;
		return true;
	}

	private static string Map( string port, string[] from, string[] to )
	{
		if ( Array.IndexOf( to, port ) >= 0 ) return port;
		var index = Array.IndexOf( from, port );
		return index >= 0 && index < to.Length && !from.Contains( to[index] ) ? to[index] : null;
	}

	internal GraphNode ReplaceNode( GraphNode node, string kind )
	{
		if ( !CanReplace( node ) || NodeCatalog.Find( kind ) is not {} type || !type.Supports( Domain ) || !CanReplaceWith( node, type, ConnectedOutputs( node ) ) )
			throw new ArgumentException( "Choose a compatible operation that keeps all connected sockets." );
		var old = Describe( node );
		var next = AddNode( kind, node.GroupId, node.Position );
		SetTitle( next, node.Title );
		Span<float> values = stackalloc float[4];
		foreach ( var input in old.Inputs )
		{
			if ( Map( input, old.Inputs, type.Inputs ) is not {} port ) continue;
			if ( node.Source( input ) is {} wire )
				ConnectInput( next.Id, port, wire.Node, wire.Output, node.GroupId );
			else if ( old.EditableInput( input ) is {} from && type.EditableInput( port ) is {} to &&
				from.Width == to.Width && node.HasOverride( from ) )
			{
				var components = values[..from.Width];
				node.ReadValues( from, components );
				SetInput( next, to, components );
			}
		}
		foreach ( var wire in OutputWires( node.Id ).ToArray() )
			ConnectInput( wire.Target, wire.Input, next.Id, Map( wire.Output, old.Outputs, type.Outputs ), node.GroupId );
		Remove( [node] );
		return next;
	}

	internal string BypassPort( GraphNode node )
	{
		if ( !CanReplace( node ) || Describe( node ) is not { Outputs.Length: 1 } type || node.Kind == "Reroute" ) return null;
		return type.Inputs.FirstOrDefault( port => node.Source( port ) != null );
	}

	internal void SetMuted( GraphNode node, bool muted )
	{
		var port = muted ? BypassPort( node ) ?? throw new ArgumentException( "Connect an input to a single-output operation before muting it." ) : null;
		node.SetBypass( this, port );
	}

	// Use normal connection checks for both ends. The transaction rolls back
	// both connections if the new output cannot feed the destination.
	internal void InsertOnWire( GraphNode node, GraphNode target, string port )
	{
		if ( target.Source( port ) is not {} source || Describe( node ) is not {} type ||
			!CanInsert( node, type ) || target == node || source.Node == node.Id )
			throw new ArgumentException( "Drop a disconnected operation onto a wire." );
		ConnectInput( node.Id, type.Inputs[0], source.Node, source.Output, node.GroupId );
		ConnectInput( target.Id, port, node.Id, type.Outputs[0], node.GroupId );
	}

	internal bool CanInsert( GraphNode node, NodeDefinition type ) =>
		type is { CanCreate: true, Inputs.Length: > 0, Outputs.Length: > 0 } && !node.IsOutput && !node.Inputs.Any() && !OutputWires( node.Id ).Any();
}
