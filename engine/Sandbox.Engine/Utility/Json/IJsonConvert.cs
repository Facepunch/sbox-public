using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sandbox;

/// <summary>
/// Allows writing JsonConverter in a more compact way, without having to pre-register them.
/// </summary>
public interface IJsonConvert
{
	public abstract static object JsonRead( ref Utf8JsonReader reader, Type typeToConvert );
	public abstract static void JsonWrite( object value, Utf8JsonWriter writer );
}

public sealed class JsonConvertFactory : JsonConverterFactory
{
	public override bool CanConvert( Type typeToConvert )
	{
		return typeToConvert.IsAssignableTo( typeof( IJsonConvert ) );
	}

	public override JsonConverter CreateConverter( Type typeToConvert, JsonSerializerOptions options )
	{
		Type constructed = typeof( JsonSerializedConvert<> ).MakeGenericType( new Type[] { typeToConvert } );

		return (JsonConverter)Activator.CreateInstance( constructed );
	}
}

file class JsonSerializedConvert<T> : JsonConverter<T> where T : IJsonConvert
{
	public override bool CanConvert( Type typeToConvert )
	{
		return typeToConvert.IsAssignableTo( typeof( IJsonConvert ) );
	}

	public override T Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		return (T)T.JsonRead( ref reader, typeToConvert );
	}

	/// <summary>
	/// Whether the <c>JsonWrite</c> that <typeparamref name="T"/> binds to gets a writer of its own, decided once
	/// (<see cref="Json.JsonWriteNeedsOwnWriter"/>): only a package's under a script class, which the runtime can't tell is
	/// game code. Everything else writes straight into the serializer's writer: the engine's own <c>JsonWrite</c>, and a
	/// package type's, before which the runtime has already taken that writer out of reuse.
	/// </summary>
	static readonly bool ownWriter = Json.JsonWriteNeedsOwnWriter( typeof( T ) );

	public override void Write( Utf8JsonWriter writer, T val, JsonSerializerOptions options )
	{
		if ( !ownWriter )
		{
			T.JsonWrite( val, writer );
			return;
		}

		var buffer = new System.Buffers.ArrayBufferWriter<byte>( 256 );
		using ( var own = new Utf8JsonWriter( buffer, new JsonWriterOptions { Encoder = writer.Options.Encoder, MaxDepth = writer.Options.MaxDepth, SkipValidation = writer.Options.SkipValidation } ) )
		{
			T.JsonWrite( val, own );
		}

		// Nothing written: the serializer reports that as it would have
		if ( buffer.WrittenCount == 0 )
			return;

		// Written token by token, so the output is what writing straight into the writer gives, indentation included
		using var document = JsonDocument.Parse( buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = Math.Max( options.MaxDepth, 64 ) } );
		document.RootElement.WriteTo( writer );
	}
}

/// <summary>
/// Converts a Unix timestamp (seconds since epoch) to a DateTimeOffset.
/// </summary>
class UnixTimestampConverter : JsonConverter<DateTimeOffset>
{
	public override DateTimeOffset Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		if ( reader.TokenType == JsonTokenType.Number )
		{
			long unixTimestamp = reader.GetInt64();
			return DateTimeOffset.FromUnixTimeSeconds( unixTimestamp );
		}

		throw new JsonException( $"Unable to convert {reader.TokenType} to DateTimeOffset" );
	}

	public override void Write( Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options )
	{
		writer.WriteNumberValue( value.ToUnixTimeSeconds() );
	}
}
