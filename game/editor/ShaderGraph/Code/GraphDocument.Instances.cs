using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal sealed partial class GraphDocument
{
	// The clipboard may predate edits to a group. Use the current definition while the
	// original still exists. A cut or a paste into another graph uses the saved snapshot.
	private JsonObject[] RefreshGroups( JsonObject[] assets )
	{
		var groups = assets.Where( item => (string)item["_class"] == GroupType )
			.Select( item => Required( item, "Identifier" ) ).ToHashSet();
		if ( groups.Count == 0 ) return assets;

		var live = new HashSet<string>();
		var result = new List<JsonObject>();
		foreach ( var item in assets )
		{
			var id = Required( item, "Identifier" );
			if ( groups.Contains( id ) && !groups.Contains( (string)item[ParentKey] ) && FindNodeOrDefault( id ) is { Kind: GroupType } group )
			{
				live.Add( id );
				foreach ( var node in WithContents( [group] ) ) result.Add( node.Export( copy: true ) );
			}
		}
		if ( live.Count == 0 ) return assets;
		var parents = assets.ToDictionary( item => Required( item, "Identifier" ), item => (string)item[ParentKey] );
		foreach ( var item in assets )
		{
			var id = Required( item, "Identifier" );
			for ( int i = 0; i < groups.Count && parents[id] is { } parent && groups.Contains( parent ); i++ ) id = parent;
			if ( !live.Contains( id ) ) result.Add( item );
		}
		return result.ToArray();
	}

	// A local group is a template with one set of socket IDs per instance. Keep the flat
	// graph executable by the compiler and older readers, even after deleting the first instance.
	private void LinkGroupCopies( JsonObject[] copies, string parent, bool sameDocument )
	{
		var groups = copies.Where( n => (string)n["_class"] == GroupType ).Select( n => (string)n["Identifier"] ).ToHashSet();
		foreach ( var copy in copies )
		{
			copy.Remove( "SharedId" );
			if ( (string)copy["_class"] == GroupType ) copy.Remove( "GroupSource" );
			if ( !sameDocument || !byId.TryGetValue( Required( copy, "Identifier" ), out var source ) ) continue;
			if ( groups.Contains( (string)copy[ParentKey] ) ) copy["SharedId"] = source.SharedId;
			if ( source.Kind != GroupType ) continue;

			for ( var id = parent; id != null; id = FindGroup( id ).GroupId )
				if ( FindGroup( id ).GroupSource == source.GroupSource )
					throw new InvalidDataException( "A group cannot contain an instance of itself." );

			copy["GroupSource"] = source.GroupSource;
		}
	}

	// Dissolving a linked group makes its direct members independent. Keep the original
	// material keys on the remaining instances, just as when duplicating a single node.
	private void UnlinkMembers( IEnumerable<GraphNode> groups, List<GraphNode> members )
	{
		// An ungroup inside a linked parent dissolves the corresponding subgroup in every copy.
		var slots = groups.Select( g => g.SharedId ).ToHashSet();
		var remaining = nodes.Where( n => n.Kind == GroupType && !slots.Contains( n.SharedId ) )
			.SelectMany( g => ChildNodes( g.Id ) ).Select( n => n.SharedId ).ToHashSet();
		HashSet<string> used = null;
		foreach ( var member in members )
		{
			if ( member.Kind == GroupType || remaining.Add( member.SharedId ) ) continue;
			member.ResetMemberId( this );
			var type = NodeCatalog.Find( member.Kind );
			if ( member.BindingName( type ) is not {} name ) continue;

			used ??= NamedParameters().Select( p => p.Key ).ToHashSet( StringComparer.OrdinalIgnoreCase );
			var key = type.HasImage ? TextureKey( name ) : MaterialKey( member, name );
			if ( string.IsNullOrEmpty( key ) ) continue;
			SetMaterialParameter( member, UniqueName( key, used ), type.HasImage ? member.TextureAttribute : member.UsesRenderAttribute );
		}
	}

	// Run once per completed edit, before it joins history. Replaying the same transaction
	// restores all siblings without running a second propagation pass.
	private void UpdateInstances( HashSet<GraphNode> changed )
	{
		// Group captions are edited on every instance directly, without touching their contents.
		if ( History.PendingEdit is { LayoutOnly: true, Port: "Title" or nameof( GraphNode.GroupDescription ) } && changed.All( n => n.Kind == GroupType ) ) return;

		GraphNode Parent( GraphNode child ) => child.GroupId is { } id ? FindNodeOrDefault( id ) : null;
		if ( !changed.Any( n => n.Kind == GroupType || n.GroupId != null ) ) return;
		var families = nodes.Where( n => n.Kind == GroupType ).ToLookup( n => n.GroupSource );
		var updated = new HashSet<string>();
		foreach ( var node in changed )
		{
			var group = node.Kind == GroupType && Contains( node.Id ) ? node : Parent( node );
			for ( ; group != null; group = Parent( group ) )
			{
				if ( !updated.Add( group.GroupSource ) ) continue;
				foreach ( var peer in families[group.GroupSource] )
				{
					if ( peer == group || !Contains( peer.Id ) ) continue;
					CopyContents( group, peer, changed );
				}
			}
		}
	}

	private void CopyContents( GraphNode source, GraphNode instance, HashSet<GraphNode> changed )
	{
		var members = WithContents( ChildNodes( source.Id ) ).ToArray();
		var previous = WithContents( ChildNodes( instance.Id ) ).ToArray();
		var repeated = members.CountBy( n => n.SharedId ).Where( p => p.Value > 1 ).Select( p => p.Key ).ToHashSet();
		var available = previous.GroupBy( n => n.SharedId ).ToDictionary( g => g.Key, g => g.ToList() );
		var ids = new Dictionary<string, string> { [source.Id] = instance.Id };
		foreach ( var member in members )
		{
			// Prefer the matching parent when a template is used more than once.
			// A single match can also have moved into or out of a subgroup.
			GraphNode existing = null;
			if ( available.TryGetValue( member.SharedId, out var pool ) && pool.Count > 0 )
			{
				existing = pool.Count == 1 && !repeated.Contains( member.SharedId )
					? pool[0] : pool.Find( n => n.GroupId == ids[member.GroupId] );
				if ( existing != null ) pool.Remove( existing );
			}
			ids.Add( member.Id, existing?.Id ?? Guid.NewGuid().ToString( "N" ) );
		}

		var oldIds = previous.Select( n => n.Id ).ToHashSet();
		var missing = available.Values.SelectMany( pool => pool ).ToArray();
		if ( missing.Length != 0 )
		{
			var removed = missing.Select( n => n.Id ).ToHashSet();
			foreach ( var node in nodes )
				foreach ( var (port, wire) in node.Inputs )
					if ( removed.Contains( wire.Node ) ) SetWire( node, port, null );
			foreach ( var node in missing ) Detach( node );
		}

		bool modified = missing.Length != 0;
		foreach ( var member in members )
		{
			var original = FindNodeOrDefault( ids[member.Id] );
			if ( original != null && !changed.Contains( member ) && original.GroupId == ids[member.GroupId] && member.Kind != GroupType ) continue;
			var data = member.Export( copy: true );
			data["Identifier"] = ids[member.Id];
			data[ParentKey] = ids[member.GroupId];
			if ( member.SharedId == ids[member.Id] ) data.Remove( "SharedId" );
			else data["SharedId"] = member.SharedId;
			if ( member.Kind == GroupType ) GraphNode.RemapGroupPorts( data, ids );
			if ( member.ParameterSource is { } parameter && ids.TryGetValue( parameter, out var owner ) ) data["ParameterSource"] = owner;
			var copy = GraphNode.Read( data );
			copy.RemapCopy( ids, member );

			// Preserve incoming wires from this caller. Outgoing wires already address its stable IDs.
			if ( original != null )
			{
				foreach ( var (port, wire) in original.Inputs )
					if ( !oldIds.Contains( wire.Node ) && copy.Source( port ) == null ) copy.SetSource( port, wire );
				if ( JsonNode.DeepEquals( original.Export( copy: true ), copy.Export() ) ) continue;
				Detach( original );
			}
			InsertNode( copy );
			modified = true;
		}

		var ports = source.DeclaredPorts.Where( p => ids.ContainsKey( p.Node ) ).Select( p => p with { Node = ids[p.Node] } ).ToArray();
		if ( !ports.SequenceEqual( instance.DeclaredPorts ) )
		{
			instance.SetGroupPorts( this, ports );
			modified = true;
		}
		if ( modified ) History.PendingEdit.InstancesChanged = true;
	}
}
