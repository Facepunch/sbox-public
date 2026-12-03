using System;
using System.Text.Json.Nodes;

namespace Editor;

/// <summary>
/// When saving a game resource, we inject information about packages used into it. We do that 
/// here in this special callback because GameResource is in engine.dll, so we can't do it in Serialize()
/// </summary>
internal static class GameResourceProcessor
{
	public static void Initialize()
	{
		GameResource.ProcessSerializedObject += ProcessGameResource;
	}

	internal static IEnumerable<string> GetCloudReferences( JsonObject jso )
	{
		return Cloud.ResolveAssetPackagesFromJson( [jso], static path => AssetSystem.FindByPath( path )?.Package )
			.Select( x => x.GetVersionedIdent() )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.OrderBy( x => x );
	}

	private static void ProcessGameResource( object target, JsonObject jso )
	{
		jso["__references"] = JsonValue.Create( GetCloudReferences( jso ) );
	}
}
