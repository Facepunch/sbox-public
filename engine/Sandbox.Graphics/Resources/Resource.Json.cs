using Sandbox.Resources;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sandbox;

public partial class Resource
{
	/// <summary>
	/// Embedded data for this resource
	/// </summary>
	[Hide, JsonIgnore]
	public EmbeddedResource? EmbeddedResource { get; set; }

	/// <summary>
	/// Read the resource from a JSON element. This is usually a string, describing the path to the resource
	/// </summary>
	static object IJsonConvert.JsonRead( ref Utf8JsonReader reader, Type typeToConvert )
	{
		return LoadJsonReference( typeToConvert, ref reader );
	}

	/// <summary>
	/// Write the resource reference to a json element. This is usually a string, describing the path to the resource
	/// </summary>
	static void IJsonConvert.JsonWrite( object value, Utf8JsonWriter writer )
	{
		if ( value is not Resource resource )
		{
			writer.WriteNullValue();
			return;
		}

		resource.WriteJsonReference( writer );
	}

	/// <summary>
	/// Load a resource with improved deferred loading support
	/// </summary>
	internal static Resource Load( Type targetType, ResourceId id )
	{
		return ResourceServices.Load( targetType, id );
	}

	/// <summary>
	/// Load a resource reference from JSON data.
	/// Handles both string paths and embedded resource objects for all resource types.
	/// </summary>
	internal static Resource LoadJsonReference( Type targetType, ref Utf8JsonReader reader )
	{
		return ResourceServices.ReadJson( targetType, ref reader );
	}

	/// <summary>
	/// Allows a resource type to override how it reference entry is written. This is generally
	/// just going to be a path to the on disk resource, but we can use this to store metadata too.
	/// </summary>
	internal virtual void WriteJsonReference( Utf8JsonWriter writer )
	{
		ResourceServices.WriteJson( this, writer );
	}
}
