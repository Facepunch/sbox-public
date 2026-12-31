using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using GroupPort = Editor.ShaderGraph.GraphNode.GroupPort;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	// Ownership is independent of connectivity: a wire always addresses the original socket.
	// Crossing a group boundary exposes a pin without introducing a shader instruction or
	// rewriting the wire. Node ids, fan-out and default values survive grouping and ungrouping.
	private const string ParentKey = "GroupId";
	internal const string GroupType = "Group";
	private const string ContentOrigin = "ContentOrigin";

	/// <summary>Nodes restored to the root when the loaded hierarchy could not reach them.</summary>
	public IReadOnlyList<string> RecoveredGroupMembers { get; } = [];

	private static IReadOnlyList<string> RepairGroupHierarchy( Dictionary<string, GraphNode> byId )
	{
		var visited = new Dictionary<GraphNode, int>();
		List<string> repaired = null;
		int walk = 0;
		foreach ( var start in byId.Values )
		{
			++walk;
			var node = start;
			while ( node.Data[ParentKey] != null && visited.TryAdd( node, walk ) )
			{
				if ( !node.IsOutput && node.GroupId is {} id &&
					byId.TryGetValue( id, out var parent ) && parent.Kind == GroupType &&
					visited.GetValueOrDefault( parent ) != walk )
				{
					node = parent;
					continue;
				}

				// Cut just the broken link. Children of this group keep their hierarchy, positions and wires.
				node.GroupId = null;
				node.Data.Remove( ParentKey );
				node.InvalidateAsset();
				(repaired ??= new()).Add( node.Id );
				break;
			}
		}
		return repaired is null ? [] : repaired;
	}

	public string Group( string name, string[] selection )
	{
		if ( string.IsNullOrWhiteSpace( name ) || selection.Length == 0 )
			throw new ArgumentException( "Give the group a name and select its nodes." );
		var ids = selection.Distinct().ToArray();
		var members = ids.Select( FindNode ).ToArray();
		var parent = members[0].GroupId;
		foreach ( var member in members )
		{
			if ( member.GroupId != parent ) throw new InvalidDataException( "Select nodes from the same graph level." );
			if ( member.IsOutput ) throw new InvalidDataException( "The graph output must stay in its document." );
		}

		var model = CreateNode( GroupType, parent, members[0].Position );
		model.Data["Title"] = name;
		model.Data[ContentOrigin] = GraphLayout.Encode( model.Position );
		InsertNode( model );
		var groupId = model.Id;
		Reparent( members, groupId );
		// Remember the initial interface even after the last external wire is removed.
		model.SetGroupPorts( this, InitialPorts( groupId, members.Length == 1 ) );
		if ( History.PendingEdit is {} edit ) edit.VisibleNodes = (parent, ids, [groupId]);
		return groupId;
	}

	/// <summary>Paste a detached selection. Only the outermost nodes move to the new canvas.</summary>
	internal string[] Paste( string text, string path, string parent, Vector2 position )
	{
		var (assets, source) = ReadSelection( text );
		if ( assets == null )
			throw new InvalidDataException( "Copy one or more shader nodes before pasting." );

		if ( source == clipboardId ) assets = RefreshGroups( assets );
		LinkGroupCopies( assets, parent, source == clipboardId );
		var shared = source == clipboardId ? SharePastedParameters( assets ) : null;
		var remapped = PrepareCopies( assets, shared: shared );
		var copies = Array.ConvertAll( assets, GraphNode.Read );
		foreach ( var node in copies )
		{
			if ( node.IsOutput ) throw new InvalidDataException( "The graph output must stay in its document." );
			if ( node.Kind == "SubgraphInput" && !IsSubgraph )
				throw new InvalidDataException( "Function inputs can only be pasted into a function." );
			if ( NodeCatalog.Find( node.Kind ) is {} type && !type.Supports( Domain ) )
				throw new InvalidDataException( $"{type.DisplayName} is unavailable in this graph." );

			PrepareLayout( node );
			node.RemapCopy( remapped );
		}
		if ( copies.Any( n => n.Kind == "SubgraphNode" ) ) GraphAssets.CheckFunctionCalls( path, FunctionGraph.Calls( copies ) );
		if ( copies.Any( n => n.GroupId != null ) ) RepairGroupHierarchy( copies.ToDictionary( n => n.Id ) );

		var roots = copies.Where( n => n.GroupId == null ).ToArray();
		var offset = position - roots.Select( n => n.Position ).Aggregate( Vector2.Min );
		foreach ( var root in roots )
		{
			root.Position += offset;
			if ( !root.Position.IsFinite ) throw new InvalidDataException( "The selection exceeds the canvas coordinate range." );
			root.GroupId = parent;
		}
		foreach ( var node in copies ) InsertNode( node );
		var ids = Array.ConvertAll( roots, n => n.Id );
		History.NoteInsertion( parent, ids );
		return ids;
	}

	/// <summary>Reserve names and assign IDs for the whole selection before reconnecting its internal wires.</summary>
	private Dictionary<string, string> PrepareCopies( IEnumerable<JsonObject> copies, string parentGroup = null, HashSet<string> shared = null )
	{
		PreparePastedInputs( copies );
		PreparePastedBindings( copies );
		var ids = copies.ToDictionary( n => GraphDocument.Required( n, "Identifier" ), _ => Guid.NewGuid().ToString( "N" ) );
		foreach ( var data in copies )
		{
			data["Identifier"] = ids[GraphDocument.Required( data, "Identifier" )];
			if ( (string)data["GroupId"] is {} parent && ids.TryGetValue( parent, out var newParent ) ) data["GroupId"] = newParent;
			else if ( parentGroup != null ) data["GroupId"] = parentGroup;
			else data.Remove( "GroupId" );
			if ( (string)data["_class"] == GroupType ) GraphNode.RemapGroupPorts( data, ids );
			if ( GraphNode.ReadParameterSource( data ) is {} source && shared?.Contains( source ) != true )
			{
				if ( ids.TryGetValue( source, out var owner ) ) data["ParameterSource"] = owner;
				else if ( !Contains( source ) ) throw new InvalidDataException( "Copy the parameter together with its references." );
			}
		}

		return ids;
	}

	public Dictionary<string, string> Duplicate( string[] selection, float? offsetX, float? offsetY )
	{
		if ( selection == null || selection.Length == 0 ) throw new ArgumentException( "Select nodes to duplicate." );
		var roots = selection.Distinct().Select( FindNode ).ToArray();
		var parent = roots[0].GroupId;
		if ( roots.Any( n => n.GroupId != parent || n.IsOutput ) )
			throw new ArgumentException( "Select sibling nodes and leave the document output in place." );

		var offset = offsetX == null && offsetY == null
			? GraphLayout.DuplicateOffset( this, roots )
			: new Vector2( offsetX ?? 32, offsetY ?? 32 );
		if ( !offset.IsFinite ) throw new ArgumentException( "Use a finite offset." );
		foreach ( var root in roots )
			if ( !(root.Position + offset).IsFinite ) throw new ArgumentException( "The offset exceeds the canvas coordinate range." );

		var originals = WithContents( roots ).ToArray();
		var copies = Array.ConvertAll( originals, n => n.Export( copy: true ) );
		LinkGroupCopies( copies, parent, true );
		var ids = PrepareCopies( copies, parent );
		for ( int i = 0; i < copies.Length; i++ )
		{
			var copy = GraphNode.Read( copies[i] );
			copy.RemapCopy( ids, originals[i] );
			InsertNode( copy );
		}

		// The canvas places copies as a set. Explicit offsets only move roots in this coordinate space.
		if ( offset != Vector2.Zero )
			foreach ( var root in roots ) FindNode( ids[root.Id] ).Position = root.Position + offset;
		History.NoteInsertion( parent, roots.Select( n => ids[n.Id] ) );
		return ids;
	}

	private IEnumerable<GraphNode> GroupInstances( GraphNode group ) =>
		History.UpdateInstances == null ? [group] : nodes.Where( n => n.IsInstanceOf( group ) );

	internal void SetGroupDescription( GraphNode group, string value )
	{
		if ( string.IsNullOrWhiteSpace( value ) ) value = null;
		foreach ( var peer in GroupInstances( group ) ) peer.SetGroupDescription( this, value );
	}

	public void RenameGroup( string id, string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) ) throw new ArgumentException( "Enter a group name." );
		SetTitle( FindGroup( id ), name );
	}

	/// <summary>Dissolve sibling groups together. Return their direct children for canvas selection.</summary>
	public List<string> Ungroup( string[] ids )
	{
		var groups = ids.ToDictionary( id => id, FindGroup );
		var members = new List<GraphNode>();
		var parent = groups.Values.FirstOrDefault()?.GroupId;
		if ( groups.Values.Any( group => group.GroupId != parent ) )
			throw new InvalidDataException( "Select groups from the same graph level." );

		// Children stay in their own canvas coordinates while the group is collapsed.
		// Translate only direct children when returning them to the parent canvas.
		var offsets = new Dictionary<string, Vector2>();
		foreach ( var (id, group) in groups )
		{
			var offset = group.Position - GraphLayout.Read( group.Data[ContentOrigin] );
			if ( offset != Vector2.Zero ) offsets[id] = offset;
		}
		// An open canvas already indexed its children. Capture that snapshot before reparenting invalidates it.
		var candidates = ids.Length == 1 && childrenByParent != null ? ChildNodes( ids[0] ) : NodeModels;
		foreach ( var model in candidates )
		{
			if ( model.GroupId is not {} owner || !groups.ContainsKey( owner ) ) continue;
			if ( offsets.TryGetValue( owner, out var offset ) )
			{
				var position = model.Position + offset;
				if ( !position.IsFinite ) throw new InvalidDataException( "Move the group closer to its contents before ungrouping." );
				History.Move( model, position );
			}
			members.Add( model );
		}
		if ( History.UpdateInstances != null ) UnlinkMembers( groups.Values, members );
		Reparent( members, parent );
		foreach ( var group in groups.Values ) Detach( group );
		var memberIds = members.Select( n => n.Id ).ToList();
		if ( History.PendingEdit is {} edit ) edit.VisibleNodes = (parent, groups.Keys.ToArray(), memberIds.ToArray());
		return memberIds;
	}

	// One ownership change per selection. Replay uses the same nodes even after their groups are detached and restored.
	private void Reparent( IReadOnlyList<GraphNode> members, string parent )
	{
		void Apply()
		{
			for ( int i = 0; i < members.Count; i++ ) members[i].GroupId = parent;
			childrenByParent = null;
		}

		if ( History.Recording )
		{
			var previous = members.Select( n => n.GroupId ).ToArray();
			History.Record( () =>
			{
				for ( int i = 0; i < members.Count; i++ ) members[i].GroupId = previous[i];
				childrenByParent = null;
			}, Apply );
		}
		Apply();
	}

	// The canvas, boundary pins and selection inspector share the same membership snapshot.
	// Insert, detach and ownership edits (including history replay) invalidate it.
	private ILookup<string, GraphNode> childrenByParent;
	internal IEnumerable<GraphNode> ChildNodes( string id ) =>
		(childrenByParent ??= byId.Values.ToLookup( n => n.GroupId ))[id];

	public IEnumerable<JsonObject> Children( string id ) => ChildNodes( id ).Select( n => n.Export() );

	/// <summary>Include descendants of selected groups once, regardless of nesting depth.</summary>
	public IEnumerable<GraphNode> WithContents( IEnumerable<GraphNode> selection )
	{
		var seen = new HashSet<GraphNode>();
		var pending = new Stack<GraphNode>( selection );
		while ( pending.TryPop( out var node ) )
		{
			if ( !seen.Add( node ) ) continue;
			yield return node;
			if ( node.Kind != GroupType ) continue;
			foreach ( var child in ChildNodes( node.Id ) ) pending.Push( child );
		}
	}

	public GraphNode FindGroup( string id )
	{
		var group = FindNode( id );
		return group.Kind == GroupType ? group : throw new InvalidDataException( $"'{id}' is not a group." );
	}

	public readonly record struct InputTarget( string Node, string Port );
	public readonly record struct GroupPin( string Node, string Port, string Label, int Width, string Description )
	{
		public InputTarget[] AdditionalInputs { get; init; }
	}

	public sealed class GroupBoundary( GraphDocument document, GraphNode group )
	{
		// Parent and depth refer only to the groups in this projection.
		internal GroupBoundary Parent;
		internal int Depth;
		public List<GraphWire> Inputs { get; } = new();
		public List<GraphWire> Outputs { get; } = new();

		public IEnumerable<GroupPin> InputPins => PublicPorts( false ).Select( Pin );
		public IEnumerable<GroupPin> OutputPins => Ports( true ).Select( Pin );

		// Imported groups can have just wires. A single output may feed many destinations.
		internal IEnumerable<GroupPort> Ports( bool? output = null )
		{
			var seen = new HashSet<(string, string, bool)>();
			foreach ( var pin in group.DeclaredPorts )
			{
				if ( (output.HasValue && output != pin.Output) || !Available( pin ) ) continue;
				if ( !pin.Output && document.IsSecondaryInput( group.Id, pin.Node, pin.Port ) ) continue;
				if ( seen.Add( (pin.Node, pin.Port, pin.Output) ) ) yield return pin;
			}
			if ( output != true )
				foreach ( var wire in Inputs )
					if ( seen.Add( (wire.Target, wire.Input, false) ) && !document.IsSecondaryInput( group.Id, wire.Target, wire.Input ) )
						yield return new( wire.Target, wire.Input, false );
			if ( output != false )
				foreach ( var wire in Outputs )
					if ( seen.Add( (wire.Source, wire.Output, true) ) ) yield return new( wire.Source, wire.Output, true );
		}

		/// <summary>Offer sockets on this level only. A nested group's private nodes stay private.</summary>
		internal IEnumerable<GroupPort> Choices()
		{
			var shown = Ports().Select( p => (p.Node, p.Port, p.Output) ).ToHashSet();
			Dictionary<string, GroupBoundary> children = null;
			foreach ( var child in document.ChildNodes( group.Id ) )
			{
				if ( child.Kind == GroupType )
				{
					children ??= document.Boundaries( group.Id );
					foreach ( var pin in children[child.Id].PublicPorts() )
						if ( !shown.Contains( (pin.Node, pin.Port, pin.Output) ) && Available( pin ) ) yield return pin with { Shared = 0 };
					continue;
				}
				if ( document.Describe( child ) is not {} type ) continue;
				foreach ( var key in type.Inputs )
					if ( child.Source( key ) == null && !shown.Contains( (child.Id, key, false) ) ) yield return new( child.Id, key, false );
				foreach ( var key in type.Outputs )
					if ( !shown.Contains( (child.Id, key, true) ) ) yield return new( child.Id, key, true );
			}
		}

		internal IEnumerable<GroupPort> PublicPorts( bool? output = null )
		{
			HashSet<int> seen = null;
			foreach ( var port in Ports( output ) )
				if ( port.Shared == 0 || (seen ??= new()).Add( port.Shared ) ) yield return port;
		}

		private bool Contains( GraphNode node ) => document.Inside( group.Id, node );

		internal bool Connected( string node, string port, bool output ) => output
			? Outputs.Any( w => w.Source == node && w.Output == port )
			: Inputs.Any( w => w.Target == node && w.Input == port );

		internal bool Available( GroupPort pin )
		{
			if ( pin.Node == null || pin.Port == null ) return false;
			var node = document.FindNodeOrDefault( pin.Node );
			if ( !Contains( node ) || document.Describe( node ) is not {} type ) return false;
			if ( pin.Output ) return type.Outputs.Contains( pin.Port );
			return type.Inputs.Contains( pin.Port ) &&
				(node.Source( pin.Port ) is not {} source || !Contains( document.FindNodeOrDefault( source.Node ) ));
		}

		private GroupPin Pin( GroupPort pin )
		{
			var (node, port, output, name) = pin;
			var model = document.FindNode( node );
			var type = document.Describe( model );
			var origin = model.InstanceName( type ) ?? type?.DisplayName ?? model.Kind;
			var socket = type?.PortLabel( port, output ) ?? port;
			var label = name ?? model.GroupPortLabel( type, port, output );
			var help = $"{origin} / {socket}. {type?.PortDescription( port, output )}".TrimEnd();
			var result = new GroupPin( node, port, label, type?.PortWidth( port, output ) ?? 0, help );
			if ( pin.Shared == 0 ) return result;
			var others = group.DeclaredPorts.Where( p => p.Shared == pin.Shared && !p.Matches( node, port ) &&
				Available( p ) && !document.IsSecondaryInput( group.Id, p.Node, p.Port ) )
				.Select( p => new InputTarget( p.Node, p.Port ) ).ToArray();
			if ( others.Length == 0 ) return result;
			var destinations = others.Select( t =>
			{
				var child = document.FindNode( t.Node );
				var definition = document.Describe( child );
				return $"{child.InstanceName( definition ) ?? definition.DisplayName} / {definition.PortLabel( t.Port, false )}";
			} );
			return result with
			{
				AdditionalInputs = others,
				Description = $"{origin} / {socket}\n{string.Join( "\n", destinations )}"
			};
		}
	}

	internal void MoveGroupPort( string id, bool output, (string Node, string Port) from, (string Node, string Port) to )
	{
		var group = FindGroup( id );
		// Imported groups may have external wires with no explicit pin yet.
		var ports = group.DeclaredPorts.Union( Boundary( id ).Ports() ).ToList();

		int Index( (string Node, string Port) key ) => ports.FindIndex( p => p.Output == output && (p.Node, p.Port) == key );
		var source = Index( from );
		var target = Index( to );
		if ( source < 0 || target < 0 || source == target ) return;

		// All destinations of a shared input travel with its visible pin.
		var pin = ports[source];
		var destination = ports[target];
		static bool SamePin( GroupPort p, GroupPort other ) => p == other || (p.Shared != 0 && p.Shared == other.Shared);
		var moved = ports.FindAll( p => SamePin( p, pin ) );
		ports.RemoveAll( p => SamePin( p, pin ) );
		var index = source < target ? ports.FindLastIndex( p => SamePin( p, destination ) ) + 1 : ports.IndexOf( destination );
		ports.InsertRange( index, moved );
		group.SetGroupPorts( this, ports.ToArray() );
	}

	internal void SetGroupPort( string id, string node, string port, bool output, string name, bool visible = true )
	{
		var boundary = Boundary( id );
		var pin = new GroupPort( node, port, output, string.IsNullOrWhiteSpace( name ) ? null : name.Trim() );
		if ( !boundary.Available( pin ) ) throw new ArgumentException( "Choose a child output or an input without an internal connection." );
		var ports = boundary.Ports().ToList();
		var index = ports.FindIndex( p => p.Node == node && p.Port == port && p.Output == output );
		if ( !visible )
		{
			if ( boundary.Connected( node, port, output ) )
				throw new ArgumentException( "Disconnect the external wire before hiding this pin." );
			if ( index < 0 ) return;
			var current = ports[index];
			ports.RemoveAll( p => p == current || (current.Shared != 0 && p.Shared == current.Shared) );
		}
		else if ( index < 0 ) ports.Add( pin );
		else
		{
			var shared = ports[index].Shared;
			ports[index] = pin with { Shared = shared };
			if ( shared != 0 )
				for ( int i = 0; i < ports.Count; i++ )
					if ( ports[i].Shared == shared ) ports[i] = ports[i] with { Name = pin.Name };
		}
		FindGroup( id ).SetGroupPorts( this, ports.ToArray() );
	}

	/// <summary>Retarget a pin and its external wires as one edit. Preserve its name and order.</summary>
	internal void ReplaceGroupPort( string group, string node, string port, GroupPort next )
	{
		var boundary = Boundary( group );
		var ports = boundary.Ports().ToArray();
		var index = Array.FindIndex( ports, p => p.Node == node && p.Port == port && p.Output == next.Output );
		if ( index < 0 || !boundary.Choices().Any( p => p.Node == next.Node && p.Port == next.Port && p.Output == next.Output ) )
			throw new ArgumentException( "Choose an available socket in this group." );

		if ( next.Output )
		{
			foreach ( var wire in boundary.Outputs )
				if ( wire.Source == node && wire.Output == port ) Connect( wire.Target, wire.Input, next.Node, next.Port );
		}
		else if ( FindNode( node ).Source( port ) is {} source )
		{
			ConnectInput( next.Node, next.Port, source.Node, source.Output, group );
			ConnectInput( node, port, null, null, group );
		}
		ports[index] = next with { Name = ports[index].Name, Shared = ports[index].Shared };
		FindGroup( group ).SetGroupPorts( this, ports );
	}

	public GroupBoundary Boundary( string id ) => ProjectGroups( [FindGroup( id )] )[id];

	public Dictionary<string, GroupBoundary> Boundaries( string level ) => ProjectGroups( ChildNodes( level ) );

	/// <summary>Project a canvas or an arbitrary selection of nested groups in one pass over the wires.</summary>
	internal Dictionary<string, GroupBoundary> ProjectGroups( IEnumerable<GraphNode> selection )
	{
		var boundaries = new Dictionary<string, GroupBoundary>();
		foreach ( var node in selection )
			if ( node?.Kind == GroupType && !boundaries.ContainsKey( node.Id ) ) boundaries.Add( node.Id, new( this, node ) );
		if ( boundaries.Count == 0 ) return boundaries;

		// Resolve only groups touched by crossing wires. Siblings share the path to
		// the nearest requested ancestor, even when intermediate groups were skipped.
		var owners = new Dictionary<string, GroupBoundary>();
		var path = new Stack<string>();
		GroupBoundary Owner( string id )
		{
			GroupBoundary owner = null;
			while ( id != null && !owners.TryGetValue( id, out owner ) )
			{
				path.Push( id );
				id = FindGroup( id ).GroupId;
			}
			while ( path.TryPop( out var group ) )
			{
				if ( boundaries.TryGetValue( group, out var boundary ) )
				{
					boundary.Parent = owner;
					boundary.Depth = (owner?.Depth ?? 0) + 1;
					owner = boundary;
				}
				owners.Add( group, owner );
			}
			return owner;
		}

		foreach ( var (target, node) in byId )
		{
			NodeDefinition definition = null;
			foreach ( var (input, source) in node.Inputs )
			{
				if ( source.Output == null ) continue;
				var parent = FindNodeOrDefault( source.Node )?.GroupId;
				if ( parent == node.GroupId ) continue;
				var from = Owner( parent );
				var to = Owner( node.GroupId );
				if ( from == to ) continue;
				// Inactive inputs, such as a named Branch's comparison, retain their wires on disk.
				definition ??= Describe( node );
				if ( definition != null && !definition.Inputs.Contains( input ) ) continue;
				AddCrossings( from, to, new( source.Node, source.Output, target, input ) );
			}
		}
		return boundaries;
	}

	// Walk both ends up to their first shared group. That group contains the whole wire.
	private static void AddCrossings( GroupBoundary from, GroupBoundary to, GraphWire wire )
	{
		while ( from != to )
		{
			if ( (from?.Depth ?? 0) > (to?.Depth ?? 0) )
			{
				from.Outputs.Add( wire );
				from = from.Parent;
			}
			else
			{
				to.Inputs.Add( wire );
				to = to.Parent;
			}
		}
	}
}
