using System.Globalization;
using System.Text.Json.Serialization;

namespace Sandbox.Internal.JsonConvert
{
	internal class Vector2IntConverter : JsonConverter<Vector2Int>
	{
		public override Vector2Int Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			if ( reader.TokenType == JsonTokenType.String )
			{
				return ReadString( ref reader );
			}

			if ( reader.TokenType == JsonTokenType.StartArray )
			{
				reader.Read();

				Vector2Int v = default;

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.x = reader.GetInt32();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.y = reader.GetInt32();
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

				Vector2Int v = default;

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
							var val = reader.GetInt32();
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

			Log.Warning( $"Vector2IntFromJson - unable to read from {reader.TokenType}" );

			return default;
		}

		private static Vector2Int ReadString( ref Utf8JsonReader reader )
		{
			// The encoded byte count bounds the decoded character count, including escaped and segmented input.
			var encodedByteCount = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
			if ( encodedByteCount <= 256 )
			{
				Span<char> buffer = stackalloc char[256];
				var charsWritten = reader.CopyString( buffer );
				if ( Vector2Int.TryParseComponents( buffer[..charsWritten], CultureInfo.InvariantCulture, out var value ) )
				{
					return value;
				}

				return default;
			}

			return Vector2Int.Parse( reader.GetString() );
		}

		public override void Write( Utf8JsonWriter writer, Vector2Int val, JsonSerializerOptions options )
		{
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( null, $"{val.x},{val.y}", out var charsWritten ) )
			{
				writer.WriteStringValue( buffer[..charsWritten] );
				return;
			}

			var formatted = $"{val.x},{val.y}";
			writer.WriteStringValue( formatted.AsSpan() );
		}

		public override Vector2Int ReadAsPropertyName( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			return ReadString( ref reader );
		}

		public override void WriteAsPropertyName( Utf8JsonWriter writer, Vector2Int value, JsonSerializerOptions options )
		{
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( null, $"{value.x},{value.y}", out var charsWritten ) )
			{
				writer.WritePropertyName( buffer[..charsWritten] );
				return;
			}

			var formatted = value.ToString();
			writer.WritePropertyName( formatted.AsSpan() );
		}

		public override bool CanConvert( Type typeToConvert )
		{
			return typeToConvert == typeof( Vector2Int ) || typeToConvert == typeof( string );
		}
	}
}
