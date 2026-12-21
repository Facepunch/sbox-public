using System.Text.Json.Nodes;
namespace Sandbox;

public partial class SceneFile
{
	/// <summary>
	/// Version 1 to 2
	/// - Title and Description moved to SceneInformation metadata component
	/// </summary>
	[Expose, JsonUpgrader( typeof( SceneFile ), 2 )]
	internal static void Upgrader_v2( JsonObject obj )
	{
		var title = obj.GetPropertyValue<string>( "Title", null );
		var description = obj.GetPropertyValue<string>( "Description", null );

		if ( string.IsNullOrEmpty( title ) && string.IsNullOrEmpty( description ) )
			return;

		//
		// Add them to the metadata
		//
		if ( obj["SceneProperties"] is JsonObject properties )
		{
			var metadata = new JsonObject();
			metadata["Title"] = Json.Parsed( title );
			metadata["Description"] = Json.Parsed( description );
			properties["Metadata"] = metadata;
		}

		if ( obj["GameObjects"] is not JsonArray gameObjects )
			return;

		var component = new JsonObject();
		component["__type"] = Json.Parsed( "SceneInformation" );
		component["Title"] = Json.Parsed( title );
		component["Description"] = Json.Parsed( description );

		var go = new JsonObject();
		go["Id"] = Json.Parsed( Guid.NewGuid() );
		go["Name"] = Json.Parsed( "Scene Information" );
		go["Enabled"] = Json.Parsed( true );
		go["Components"] = new JsonArray( component );

		gameObjects.Insert( 0, go );
	}
}
