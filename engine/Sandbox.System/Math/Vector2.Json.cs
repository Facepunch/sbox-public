using System.Globalization;
using System.Text.Json.Serialization;

namespace Sandbox.Internal.JsonConvert
{
	internal class Vector2Converter : JsonConverter<Vector2>
	{
		public override Vector2 Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			if ( reader.TokenType == JsonTokenType.String )
			{
				return ReadString( ref reader );
			}

			if ( reader.TokenType == JsonTokenType.StartArray )
			{
				reader.Read();

				Vector2 v = default;

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.x = reader.GetSingle();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.y = reader.GetSingle();
					reader.Read();
				}

				while ( reader.TokenType != JsonTokenType.EndArray )
				{
					reader.Read();
				}

				return v;
			}

			if ( reader.TokenType == JsonTokenType.StartObject )
			{
				reader.Read();

				Vector2 v = default;

				while ( reader.TokenType != JsonTokenType.EndObject )
				{
					if ( reader.TokenType == JsonTokenType.PropertyName )
					{
						var isX = reader.ValueTextEquals( "x"u8 );
						var isY = reader.ValueTextEquals( "y"u8 );
						// Keep validating unknown names so malformed UTF-8 still throws.
						if ( !isX && !isY )
						{
							_ = reader.GetString();
						}
						reader.Read();

						if ( reader.TokenType == JsonTokenType.Number )
						{
							var val = reader.GetSingle();
							if ( isX ) v.x = val;
							if ( isY ) v.y = val;
						}
						reader.Read();
					}
					else
					{
						reader.Read();
					}
				}

				return v;
			}

			Log.Warning( $"Vector2FromJson - unable to read from {reader.TokenType}" );

			return default;
		}

		private static Vector2 ReadString( ref Utf8JsonReader reader )
		{
			// The encoded byte count bounds the decoded character count, including escaped and segmented input.
			var encodedByteCount = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
			if ( encodedByteCount <= 256 )
			{
				Span<char> buffer = stackalloc char[256];
				var charsWritten = reader.CopyString( buffer );
				if ( Vector2.TryParseComponents( buffer[..charsWritten], CultureInfo.InvariantCulture, out var value ) )
				{
					return value;
				}

				return default;
			}

			return Vector2.Parse( reader.GetString() );
		}

		public override void Write( Utf8JsonWriter writer, Vector2 val, JsonSerializerOptions options )
		{
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( CultureInfo.InvariantCulture, $"{val.x:G9},{val.y:G9}", out var charsWritten ) )
			{
				writer.WriteStringValue( buffer[..charsWritten] );
				return;
			}

			var formatted = string.Create( CultureInfo.InvariantCulture, $"{val.x:G9},{val.y:G9}" );
			writer.WriteStringValue( formatted.AsSpan() );
		}

		public override Vector2 ReadAsPropertyName( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			return ReadString( ref reader );
		}

		public override void WriteAsPropertyName( Utf8JsonWriter writer, Vector2 value, JsonSerializerOptions options )
		{
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( CultureInfo.InvariantCulture, $"{value.x:G9},{value.y:G9}", out var charsWritten ) )
			{
				writer.WritePropertyName( buffer[..charsWritten] );
				return;
			}

			var formatted = string.Create( CultureInfo.InvariantCulture, $"{value.x:G9},{value.y:G9}" );
			writer.WritePropertyName( formatted.AsSpan() );
		}

		public override bool CanConvert( Type typeToConvert )
		{
			return typeToConvert == typeof( Vector2 ) || typeToConvert == typeof( string );
		}

	}
}
