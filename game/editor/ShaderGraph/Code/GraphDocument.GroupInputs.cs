using System;
using System.Collections.Generic;
using System.Linq;
using GroupPort = Editor.ShaderGraph.GraphNode.GroupPort;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	// Collapse only at creation. A user can still add two independent inputs and feed both
	// from the same source later without changing the group's published interface.
	private GroupPort[] InitialPorts( string group, bool singleNode )
	{
		var boundary = Boundary( group );
		var exposed = boundary.Ports();
		// Wrapping one node keeps its whole interface. Larger groups only expose crossing wires.
		if ( singleNode ) exposed = exposed.Concat( boundary.Choices() );
		var ports = exposed.ToArray();
		Dictionary<OutputSocket, int> sources = null;
		for ( int i = 0; i < ports.Length; i++ )
		{
			var pin = ports[i];
			if ( pin.Output || FindNode( pin.Node ).Source( pin.Port ) is not {} source ) continue;
			sources ??= new();
			if ( sources.TryAdd( source, i ) ) continue;

			var first = sources[source];
			if ( ports[first].Shared == 0 )
			{
				var from = FindNodeOrDefault( source.Node );
				var label = from?.GroupPortLabel( Describe( from ), source.Output, true );
				ports[first] = ports[first] with { Name = label, Shared = first + 1 };
			}
			ports[i] = ports[first] with { Node = pin.Node, Port = pin.Port };
		}
		return ports.OrderBy( Label, StringComparer.OrdinalIgnoreCase ).ToArray();

		string Label( GroupPort pin )
		{
			var node = FindNode( pin.Node );
			return pin.Name ?? node.GroupPortLabel( Describe( node ), pin.Port, pin.Output );
		}
	}

	private bool Inside( string group, GraphNode node )
	{
		while ( node?.GroupId is {} id )
		{
			if ( id == group ) return true;
			node = FindNodeOrDefault( id );
		}
		return false;
	}

	// A nested group presents its first surviving destination to the parent canvas.
	private bool IsSecondaryInput( string level, string node, string port )
	{
		for ( var id = FindNode( node ).GroupId; id != null && id != level; id = FindGroup( id ).GroupId )
		{
			var group = FindGroup( id );
			var shared = SharedInput( group, node, port );
			if ( shared == 0 ) continue;
			var first = group.DeclaredPorts.FirstOrDefault( p => p.Shared == shared && Inside( id, FindNodeOrDefault( p.Node ) ) );
			if ( !first.Matches( node, port ) ) return true;
		}
		return false;
	}

	private static int SharedInput( GraphNode group, string node, string port )
	{
		var pins = group.DeclaredPorts;
		for ( int i = 0; i < pins.Count; i++ )
			if ( pins[i].Matches( node, port ) ) return pins[i].Shared;
		return 0;
	}

	/// <summary>Fan out one group input. Each child keeps its own default when the external wire is unplugged.</summary>
	internal void LinkGroupInput( string group, string node, string port, string target, string input, bool connected = true )
	{
		if ( !connected )
		{
			var owner = FindGroup( group );
			if ( SharedInput( owner, node, port ) != SharedInput( owner, target, input ) )
				throw new ArgumentException( "That destination belongs to a different input." );
			DetachBranch( owner, target, input );
			ConnectInput( target, input, null, null, group );
			return;
		}

		var boundary = Boundary( group );
		var ports = boundary.Ports().ToList();
		var index = ports.FindIndex( p => p.Matches( node, port ) );
		if ( index < 0 || !boundary.Choices().Any( p => p.Matches( target, input ) ) )
			throw new ArgumentException( "Drag from a group input to a free child input." );

		var pin = ports[index];
		if ( FindNode( node ).Source( port ) is {} source )
			ConnectInput( target, input, source.Node, source.Output, group );
		if ( pin.Shared == 0 )
			ports[index] = pin = pin with { Shared = ports.Max( p => p.Shared ) + 1 };
		var last = ports.FindLastIndex( p => p.Shared == pin.Shared );
		ports.Insert( last + 1, pin with { Node = target, Port = input } );
		FindGroup( group ).SetGroupPorts( this, ports.ToArray() );
	}

	internal void DisconnectInput( string level, string node, string port )
	{
		if ( level != null && FindGroup( level ) is {} owner && SharedInput( owner, node, port ) != 0 )
			DetachBranch( owner, node, port );
		ConnectInput( node, port, null, null, level );
	}

	/// <summary>Remove just the branch under the pointer. Other destinations keep the pin and its wire.</summary>
	private void DetachBranch( GraphNode owner, string node, string port )
	{
		var shared = SharedInput( owner, node, port );
		if ( shared == 0 || !Inside( owner.Id, FindNode( node ) ) )
			throw new ArgumentException( "Choose a branch of a shared group input." );
		var ports = owner.DeclaredPorts.Where( p => !p.Matches( node, port ) ).ToArray();
		var remaining = Array.FindIndex( ports, p => p.Shared == shared );
		if ( remaining >= 0 && Array.FindLastIndex( ports, p => p.Shared == shared ) == remaining )
			ports[remaining] = ports[remaining] with { Shared = 0 };
		owner.SetGroupPorts( this, ports );
	}

	// Hover and drop visit the same destinations. Recurse only into groups below the
	// current boundary. Every child wire is checked and recorded in one history edit.
	private string TryConnectInput( string target, string input, string source, string output, string level, bool apply )
	{
		if ( CheckConnection( target, input, source, ref output, restoreExisting: false ) is {} error ) return error;
		var node = FindNode( target );
		if ( node.GroupId != null && node.GroupId != level )
		{
			var origin = string.IsNullOrEmpty( source ) ? null : FindNode( source );
			for ( var id = node.GroupId; id != null && id != level; id = FindGroup( id ).GroupId )
			{
				var group = FindGroup( id );
				var shared = SharedInput( group, target, input );
				if ( shared == 0 ) continue;
				if ( Inside( id, origin ) )
				{
					if ( apply ) DetachBranch( group, target, input );
					break;
				}
				foreach ( var pin in group.DeclaredPorts )
				{
					if ( pin.Shared != shared || pin.Matches( target, input ) ) continue;
					if ( !Inside( id, FindNodeOrDefault( pin.Node ) ) || IsSecondaryInput( id, pin.Node, pin.Port ) ) continue;
					if ( TryConnectInput( pin.Node, pin.Port, source, output, id, apply ) is {} issue ) return issue;
				}
			}
		}
		if ( apply ) SetWire( node, input, string.IsNullOrEmpty( source ) ? null : new( source, output ) );
		return null;
	}
}
