using System.Text.Json;

namespace Sandbox;

/// <summary>
/// Allows writing JsonConverter in a more compact way, without having to pre-register them.
/// </summary>
public interface IJsonConvert
{
	public abstract static object JsonRead( ref Utf8JsonReader reader, Type typeToConvert );
	public abstract static void JsonWrite( object value, Utf8JsonWriter writer );
}
