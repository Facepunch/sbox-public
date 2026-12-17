using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Schema;

namespace Editor.ModelDoc;

internal static class ModelDocNodeLabels
{
	private static readonly Dictionary<string, string> s_listTitles = new( StringComparer.Ordinal )
	{
		["AnimConstraintList"] = "Anim Constraints",
		["AttachmentList"] = "Attachments",
		["BodyGroupList"] = "Body Groups",
		["BoneMarkupList"] = "Bone Markup",
		["BreakPieceList"] = "Break Pieces",
		["GameDataList"] = "Game Data",
		["HitboxSetList"] = "Hitbox Sets",
		["LODGroupList"] = "LOD Groups",
		["MaterialGroupList"] = "Material Groups",
		["ModelModifierList"] = "Modifiers",
		["MorphControlList"] = "Morph Controls",
		["MorphRuleList"] = "Morph Rules",
		["PhysicsJointList"] = "Physics Joints",
		["PhysicsShapeList"] = "Physics Shapes",
		["PrefabList"] = "Prefabs",
		["RenderMeshList"] = "Render Meshes",
		["WeightListList"] = "Weight Lists"
	};

	private static readonly Dictionary<string, string> s_typeTitles = new( StringComparer.Ordinal )
	{
		["DefaultMaterialGroup"] = "Default",
		["LODGroup"] = "LOD Group",
		["RootNode"] = "Model"
	};

	public static string TypeTitle( string className )
	{
		if ( s_listTitles.TryGetValue( className, out var list ) )
			return list;
		if ( s_typeTitles.TryGetValue( className, out var title ) )
			return title;

		var display = ModelDocPropertyAdapter.GetDisplayName( className );
		return display.StartsWith( "Model Modifier ", StringComparison.Ordinal ) ? display["Model Modifier ".Length..] : display;
	}

	public static string Name( ModelDocNode node ) => node?.Name.Trim() ?? "";

	public static bool HasName( ModelDocNode node ) =>
		node.TryGetMember( "name", out _ ) || node.TryGetMember( "node_name", out _ ) ||
		node.Schema is { } schema && ModelDocSchemaData.Instance.GetInheritedAttributes( schema.ClassName )
			.Any( x => x.SerializedName is "name" or "node_name" );

	public static string Title( ModelDocNode node, ModelDocNode parent = null )
	{
		if ( node is null )
			return "";

		var name = Name( node );
		if ( name.Length > 0 )
			return name;

		if ( IsList( node ) )
			return TypeTitle( node.ClassName );

		if ( ModelDocPrefabs.IsPrefab( node ) && ModelDocPrefabs.GetTarget( node ) is { Length: > 0 } target )
			return System.IO.Path.GetFileNameWithoutExtension( target );

		return Summary( node, parent ) ?? TypeTitle( node.ClassName );
	}

	public static string Detail( ModelDocNode node, ModelDocNode parent = null )
	{
		if ( node is null )
			return "";

		var parts = new List<string>();

		if ( ModelDocPrefabs.IsPrefab( node ) )
		{
			parts.Add( "prefab" );
			var target = System.IO.Path.GetFileNameWithoutExtension( ModelDocPrefabs.GetTarget( node ) );
			if ( Name( node ).Length > 0 && !string.Equals( target, Name( node ), StringComparison.OrdinalIgnoreCase ) )
				parts.Add( target );
		}

		if ( node.TryGetMember( "note", out var note ) && note is Kv3StringValue { Value: { Length: > 0 } text } )
			parts.Add( text );

		return string.Join( " · ", parts );
	}

	public static bool IsNamed( ModelDocNode node ) => Name( node ).Length > 0 || IsList( node );

	public static bool IsList( ModelDocNode node ) =>
		node.Schema?.CreationBehavior == ModelDocNodeCreationBehavior.OmnipresentSingleton;

	// What tells an unnamed node apart from its siblings. Pass the parent when it's known; looking it up walks the document.
	private static string Summary( ModelDocNode node, ModelDocNode parent )
	{
		switch ( node.ClassName )
		{
			case "LODGroup":
				{
					var level = LodLevel( node, parent );

					// An auto level builds its meshes, so it has no list of its own to count
					if ( ModelDocKv3Read.Number( node, "auto_simplify_mode" ) != 0 )
						return $"LOD {level} · auto {ModelDocKv3Read.Number( node, "auto_reduction", 0.5f ) * 100:0}%";

					var meshes = Count( node, "meshes" );
					return $"LOD {level} · {Plural( meshes, "mesh", "meshes" )}";
				}

			case "BodyGroupChoice":
				{
					var index = (parent ?? node.Parent)?.Children.Where( x => x.ClassName == "BodyGroupChoice" ).ToList().IndexOf( node ) ?? 0;
					var meshes = Strings( node, "meshes" );
					return meshes.Count switch
					{
						0 => $"{index} · empty",
						1 => $"{index} · {meshes[0]}",
						_ => $"{index} · {meshes[0]} +{meshes.Count - 1}"
					};
				}
		}

		if ( Text( node, "parent_body" ) is { Length: > 0 } parentBody && Text( node, "child_body" ) is { Length: > 0 } childBody )
			return $"{parentBody} → {childBody}";

		if ( Text( node, "filename" ) is { Length: > 0 } file )
			return System.IO.Path.GetFileNameWithoutExtension( file );

		if ( Text( node, "game_class" ) is { Length: > 0 } gameClass )
			return gameClass;

		var type = TypeTitle( node.ClassName );
		foreach ( var member in new[] { "parent_bone", "target_bone", "bone_name" } )
		{
			if ( Text( node, member ) is { Length: > 0 } bone )
				return $"{ShortType( type )} on {bone}";
		}

		return null;
	}

	// "Physics Shape Capsule" reads as "Capsule" once it sits under Physics Shapes
	private static string ShortType( string type )
	{
		foreach ( var prefix in new[] { "Physics Shape ", "Hitbox ", "Anim Constraint " } )
		{
			if ( type.StartsWith( prefix, StringComparison.Ordinal ) && type.Length > prefix.Length )
				return type[prefix.Length..];
		}

		return type;
	}

	private static string Text( ModelDocNode node, string member ) => ModelDocKv3Read.String( node, member ).Trim();

	// Native orders LODs by switch threshold, so the level is the rank, not the position in the list
	internal static int LodLevel( ModelDocNode node, ModelDocNode parent = null )
	{
		var siblings = (parent ?? node.Parent)?.Children.Where( x => x.ClassName == "LODGroup" ).ToList() ?? [node];
		return siblings
			.Select( ( x, i ) => (Node: x, Threshold: ModelDocKv3Read.Number( x, "switch_threshold" ), Index: i) )
			.OrderBy( x => x.Threshold ).ThenBy( x => x.Index )
			.ToList()
			.FindIndex( x => x.Node.Equals( node ) );
	}

	private static string Plural( int count, string one, string many ) =>
		$"{count} {(count == 1 ? one : many)}";

	private static int Count( ModelDocNode node, string member ) =>
		node.TryGetMember( member, out var value ) && value is Kv3ArrayValue array ? array.Values.Count : 0;

	private static List<string> Strings( ModelDocNode node, string member ) =>
		node.TryGetMember( member, out var value ) && value is Kv3ArrayValue array
			? [.. array.Values.OfType<Kv3StringValue>().Select( x => x.Value )]
			: [];
}
