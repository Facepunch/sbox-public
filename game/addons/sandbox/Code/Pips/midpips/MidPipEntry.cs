using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// One entry in a replicated wire. The concrete entry type lets a new client read the list
/// even before it has seen a MidPip. Dupes keep their existing type-tagged JSON format.
/// </summary>
/// <param name="Value">The MidPip and its saved settings.</param>
[JsonConverter( typeof( MidPipEntry.Converter ) )]
public readonly record struct MidPipEntry( MidPip Value )
{
	internal sealed class Converter : JsonConverter<MidPipEntry>
	{
		/// <summary>
		/// Restores the MidPip type and its settings from a saved wire.
		/// </summary>
		public override MidPipEntry Read( ref Utf8JsonReader reader, Type type, JsonSerializerOptions options )
		{
			return new( JsonSerializer.Deserialize<AnyOfType<MidPip>>( ref reader, options ).Value );
		}

		/// <summary>
		/// Saves the MidPip using the same representation as the inspector's type picker.
		/// </summary>
		public override void Write( Utf8JsonWriter writer, MidPipEntry entry, JsonSerializerOptions options )
		{
			JsonSerializer.Serialize( writer, new AnyOfType<MidPip>( entry.Value ), options );
		}
	}
}
