using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Sandbox;

/// <summary>
/// JSON converter that handles BinaryBlob serialization
/// </summary>
internal class BinaryConvert : JsonConverterFactory
{
	public override bool CanConvert( Type typeToConvert )
	{
		return typeof( BlobData ).IsAssignableFrom( typeToConvert );
	}

	public override JsonConverter CreateConverter( Type typeToConvert, JsonSerializerOptions options )
	{
		return (JsonConverter)Activator.CreateInstance(
			typeof( BinaryBlobConverter<> ).MakeGenericType( typeToConvert ) );
	}

	// Longer strings than about 160 MB can't be read back, which the biggest blobs are. A multiple of 3 is base64 without padding
	const int PieceSize = 48 << 20;

	/// <summary>Blob data as it's written in JSON: an array of base64 strings.</summary>
	internal static JsonArray WriteInline( byte[] data )
	{
		var pieces = new JsonArray();
		for ( int i = 0; i < data.Length; i += PieceSize )
			pieces.Add( JsonValue.Create( data.Length <= PieceSize ? data : data[i..Math.Min( i + PieceSize, data.Length )] ) );

		return pieces;
	}

	internal static byte[] ReadInline( JsonNode json ) => Join( json.AsArray().Select( x => x.Deserialize<byte[]>() ).ToArray() );

	static byte[] Join( IReadOnlyList<byte[]> pieces )
	{
		if ( pieces.Count == 1 ) return pieces[0];

		var data = new byte[pieces.Sum( x => x.Length )];
		int length = 0;
		foreach ( var piece in pieces )
		{
			piece.CopyTo( data, length );
			length += piece.Length;
		}

		return data;
	}

	private class BinaryBlobConverter<T> : JsonConverter<T> where T : BlobData
	{
		public override T Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			// Read the $blob reference
			if ( reader.TokenType != JsonTokenType.StartObject )
				return null;

			Guid? blobGuid = null;
			byte[] inline = null;

			while ( reader.Read() )
			{
				if ( reader.TokenType == JsonTokenType.EndObject )
					break;

				if ( reader.TokenType == JsonTokenType.PropertyName )
				{
					var propertyName = reader.GetString();
					reader.Read();

					if ( propertyName == BlobDataSerializer.InlineKey && reader.TokenType == JsonTokenType.StartArray )
					{
						var pieces = new List<byte[]>();
						while ( reader.Read() && reader.TokenType != JsonTokenType.EndArray )
							pieces.Add( reader.GetBytesFromBase64() );

						inline = Join( pieces );
					}
					else if ( propertyName == BlobDataSerializer.ReferenceKey && reader.TokenType == JsonTokenType.String )
					{
						if ( Guid.TryParse( reader.GetString(), out var guid ) )
						{
							blobGuid = guid;
						}
					}
					else
					{
						// Skip any other properties (e.g. the "$refs" array used by the compiler).
						reader.Skip();
					}
				}
			}

			if ( blobGuid.HasValue )
			{
				return BlobDataSerializer.ReadBlob( blobGuid.Value, typeToConvert, inline ) as T;
			}

			return null;
		}

		public override void Write( Utf8JsonWriter writer, T value, JsonSerializerOptions options )
		{
			// Register blob and write $blob reference
			var guid = BlobDataSerializer.RegisterBlob( value, out var inline );

			writer.WriteStartObject();
			writer.WriteString( BlobDataSerializer.ReferenceKey, guid.ToString() );

			if ( inline is not null )
			{
				writer.WriteStartArray( BlobDataSerializer.InlineKey );
				for ( int i = 0; i < inline.Length; i += PieceSize )
					writer.WriteBase64StringValue( inline.AsSpan( i, Math.Min( PieceSize, inline.Length - i ) ) );
				writer.WriteEndArray();
			}

			// Emit asset references for resource compiler detection.
			if ( value is IBlobReferences references )
			{
				writer.WriteStartArray( "$refs" );
				foreach ( var path in references.GetReferencedResources() )
				{
					if ( !string.IsNullOrWhiteSpace( path ) )
						writer.WriteStringValue( path );
				}
				writer.WriteEndArray();
			}

			writer.WriteEndObject();
		}
	}
}
