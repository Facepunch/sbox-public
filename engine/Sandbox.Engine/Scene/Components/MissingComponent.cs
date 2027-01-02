using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// This is added when a component is missing. It will store the json data of the missing component, so we don't lose any data.
/// </summary>
[Expose, Hide]
public class MissingComponent : Component
{
	string json { get; }

	// Nothing else knows about its binary data, which has to go wherever this is saved
	readonly Dictionary<Guid, byte[]> binaryData;

	public MissingComponent( JsonObject jso )
	{
		binaryData = BlobDataSerializer.Detach( ref jso );
		json = jso.ToJsonString();
		Flags |= ComponentFlags.Error;
	}

	internal MissingComponent( MissingComponent original )
	{
		(json, binaryData) = (original.json, original.binaryData);
		Flags |= ComponentFlags.Error;
	}

	/// <summary>
	/// Get the Json data that was deserialized
	/// </summary>
	public JsonObject GetJson()
	{
		return JsonObject.Parse( json ) as JsonObject;
	}

	/// <summary>
	/// The JSON, with its binary data in what it's being written to.
	/// </summary>
	internal JsonObject GetJsonWithData()
	{
		var jso = GetJson();
		if ( binaryData is not null ) BlobDataSerializer.Attach( jso, binaryData );
		return jso;
	}
}
