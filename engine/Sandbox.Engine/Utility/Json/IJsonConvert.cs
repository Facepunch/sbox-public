using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sandbox;

class JsonConvertFactory : JsonConverterFactory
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

	/// <summary>
	/// Only component types can be dictionary keys: their JSON is a reference that reads back to the same instance.
	/// Other types keep the serializer's default (unsupported) dictionary key behaviour.
	/// </summary>
	static readonly bool supportsPropertyName = typeof( T ).IsAssignableTo( typeof( Component ) );

	/// <summary>
	/// Lets a component type be a dictionary key: the key is the component reference JSON <c>JsonRead</c> reads, held as a string.
	/// </summary>
	public override T ReadAsPropertyName( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
	{
		if ( !supportsPropertyName )
			return base.ReadAsPropertyName( ref reader, typeToConvert, options );

		var text = reader.GetString();
		var keyReader = new Utf8JsonReader( System.Text.Encoding.UTF8.GetBytes( text ?? "" ), new JsonReaderOptions { MaxDepth = Math.Max( options.MaxDepth, 64 ) } );

		if ( !keyReader.Read() )
			throw new JsonException( $"Dictionary key '{text}' is not valid for {typeof( T )}" );

		var result = (T)T.JsonRead( ref keyReader, typeToConvert );

		// The key must be exactly one value, nothing after the reference
		if ( keyReader.Read() )
			throw new JsonException( $"Dictionary key '{text}' has trailing data for {typeof( T )}" );

		return result;
	}

	/// <summary>
	/// Writes a component key as the reference JSON <c>JsonWrite</c> gives, as a string. Always into a writer of its own, so
	/// <c>JsonWrite</c> never sees the serializer's writer.
	/// </summary>
	public override void WriteAsPropertyName( Utf8JsonWriter writer, T value, JsonSerializerOptions options )
	{
		if ( !supportsPropertyName )
		{
			base.WriteAsPropertyName( writer, value, options );
			return;
		}

		var buffer = new System.Buffers.ArrayBufferWriter<byte>( 256 );
		using ( var own = new Utf8JsonWriter( buffer, new JsonWriterOptions { Encoder = writer.Options.Encoder, MaxDepth = writer.Options.MaxDepth } ) )
		{
			T.JsonWrite( value, own );
		}

		if ( buffer.WrittenCount == 0 )
			throw new JsonException( $"{typeof( T )} wrote nothing for a dictionary key" );

		writer.WritePropertyName( System.Text.Encoding.UTF8.GetString( buffer.WrittenSpan ) );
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
