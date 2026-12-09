namespace Sandbox;

using System;
using System.Text.Json;

public partial class Doo : IJsonConvert
{
	/// <summary>
	/// Deserializes a Doo from JSON.
	/// </summary>
	public static object JsonRead( ref Utf8JsonReader reader, Type typeToConvert )
	{
		if ( reader.TokenType != JsonTokenType.StartObject )
			throw new JsonException( "Expected StartObject" );

		// Check if we're allowed to deserialize scripts, this is
		// forbidden when reading JSON from untrusted sources (non-hosts)

		Json.AssertCanDeserializeScripts();

		var doo = new Doo();
		List<SceneInput> inputs = null;

		while ( reader.Read() )
		{
			if ( reader.TokenType == JsonTokenType.EndObject )
				break;

			if ( reader.TokenType != JsonTokenType.PropertyName )
				throw new JsonException( "Expected PropertyName" );

			var propName = reader.GetString();
			reader.Read();

			switch ( propName )
			{
				case "source":
					doo.Source = reader.GetString();
					break;
				case "references":
					doo.References = Json.Deserialize<List<Variant>>( ref reader );
					break;
				case "inputs":
					inputs = Json.Deserialize<List<SceneInput>>( ref reader );
					break;
				case "legacy":
					doo.UsesLegacyEvent = reader.GetBoolean();
					break;
				case "body":
					doo.Body = Json.Deserialize<List<Block>>( ref reader );
					break;
				default:
					reader.Skip();
					break;
			}
		}

		if ( !doo.TryConvertToScript( out var converted, out _ ) ) return doo;
		return inputs is { Count: > 0 } ? converted.WithSource( converted.Source, inputs ) : converted;
	}

	/// <summary>
	/// Serializes a Doo to JSON.
	/// </summary>
	public static void JsonWrite( object value, Utf8JsonWriter writer )
	{
		var doo = (Doo)value;
		writer.WriteStartObject();
		if ( doo.Source is not null )
		{
			writer.WriteString( "source", doo.Source );
			if ( doo.Inputs.Count > 0 )
			{
				writer.WritePropertyName( "inputs" );
				Json.Serialize( writer, doo.Inputs );
			}
			if ( doo.UsesLegacyEvent ) writer.WriteBoolean( "legacy", true );
			if ( doo.References is { Count: > 0 } )
			{
				writer.WritePropertyName( "references" );
				Json.Serialize( writer, doo.References );
			}
		}
		else
		{
			writer.WritePropertyName( "body" );
			Json.Serialize( writer, doo.Body );
		}
		writer.WriteEndObject();
	}
}
