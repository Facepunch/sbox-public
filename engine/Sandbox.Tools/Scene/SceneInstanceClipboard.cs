using System;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor;

/// <summary>Carries scene-local links with copied objects without exposing them as assets.</summary>
internal static class SceneInstanceClipboard
{
	/// <summary>Preserves the usual clipboard format when no extra context is needed.</summary>
	internal static string Write( Scene scene, IEnumerable<GameObject> selection, IEnumerable<JsonObject> objects )
	{
		var roots = selection.SelectMany( x => x.GetAllObjects( false ) ).Select( x => x.Id );
		var state = scene.ExportInstanceState( roots );
		var plane = SceneEditorSession.Resolve( scene )?.WorkPlane.Rotation ?? Rotation.Identity;
		if ( state.Instances.IsEmpty && plane == Rotation.Identity )
			return Json.Serialize( objects );

		return new JsonObject
		{
			["Scene"] = JsonValue.Create( scene.Id ),
			["WorkPlaneRotation"] = Json.ToNode( plane ),
			["GameObjects"] = new JsonArray( objects.Select( x => (JsonNode)x ).ToArray() ),
			["Instances"] = Json.ToNode( state )
		}.ToJsonString();
	}

	/// <summary>Reads ordinary objects or an instance-aware scene clipboard package.</summary>
	internal static (JsonObject[] Objects, SceneInstanceState Instances) Read( Scene scene, string text )
		=> Read( scene, text, out _ );

	internal static (JsonObject[] Objects, SceneInstanceState Instances) Read( Scene scene, string text, out Rotation workPlane )
	{
		workPlane = Rotation.Identity;
		var node = JsonNode.Parse( text );
		var objects = ReadObjects( node );
		if ( node is not JsonObject package )
			return (objects, SceneInstanceState.Empty);

		if ( package["WorkPlaneRotation"] is { } rotation )
			workPlane = Json.FromNode<Rotation>( rotation );

		var state = Json.FromNode<SceneInstanceState>( package["Instances"] );
		if ( package["Scene"]?.GetValue<Guid>() != scene.Id )
			state = Scene.ForkInstanceSources( state );
		return (objects, state);
	}

	/// <summary>Reads expanded objects without importing authoring links, for consumers such as Hammer.</summary>
	internal static JsonObject[] ReadObjects( string text ) => ReadObjects( JsonNode.Parse( text ) );

	private static JsonObject[] ReadObjects( JsonNode node )
	{
		var objects = node as JsonArray ?? (node as JsonObject)?["GameObjects"] as JsonArray
			?? throw new JsonException( "The clipboard does not contain scene objects." );
		return objects.Select( x => x as JsonObject ?? throw new JsonException( "The clipboard contains an invalid scene object." ) ).ToArray();
	}

	/// <summary>
	/// Serializes an object for the clipboard. A nested prefab instance is pasted outside of its outer
	/// instance, so it is written as a full prefab instance with its own patch and mappings.
	/// </summary>
	internal static JsonObject Serialize( GameObject go )
	{
		if ( go.IsNestedPrefabInstanceRoot && !go.IsOutermostPrefabInstanceRoot )
			return go.PrefabInstance.SerializeAsFullInstance();

		return go.Serialize();
	}

	/// <summary>Pastes fresh object identities while keeping copies of the same definition linked.</summary>
	internal static GameObject Paste( Scene scene, JsonObject template, SceneInstanceState instances )
	{
		var json = template.DeepClone().AsObject();
		var ids = SceneUtility.MakeIdGuidsUnique( json );
		using var blobs = BlobDataSerializer.LoadFrom( json );
		var go = scene.CreateObject();
		go.Deserialize( json, new GameObject.DeserializeOptions { TransformOverride = CopiedTransform( json ) } );
		if ( !instances.Instances.IsEmpty )
			scene.ImportInstanceLinks( instances, ids );
		return go;
	}

	/// <summary>
	/// Copy writes the world transform onto the object. A prefab instance is rebuilt from its patch
	/// on load, which would drop that, so it is applied as an override instead.
	/// </summary>
	internal static Transform? CopiedTransform( JsonObject json )
	{
		if ( json["Position"] is not { } position )
			return null;

		return new Transform(
			Json.FromNode<Vector3>( position ),
			json["Rotation"] is { } rotation ? Json.FromNode<Rotation>( rotation ) : Rotation.Identity,
			json["Scale"] is { } scale ? Json.FromNode<Vector3>( scale ) : Vector3.One );
	}
}
