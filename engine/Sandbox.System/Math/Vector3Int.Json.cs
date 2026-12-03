using System.Globalization;
using System.Text.Json.Serialization;

namespace Sandbox.Internal.JsonConvert
{
	internal class Vector3IntConverter : JsonConverter<Vector3Int>
	{
		public override Vector3Int Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			if ( reader.TokenType == JsonTokenType.Null )
			{
				return default;
			}

			if ( reader.TokenType == JsonTokenType.String )
			{
				return ReadString( ref reader );
			}

			if ( reader.TokenType == JsonTokenType.StartArray )
			{
				reader.Read();

				Vector3Int v = default;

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

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.z = reader.GetInt32();
					reader.Read();
				}

				while ( reader.TokenType != JsonTokenType.EndArray )
				{
					reader.Read();
				}

				return v;
			}

			Log.Warning( $"Vector3IntFromJson - unable to read from {reader.TokenType}" );

			return default;
		}

		private static Vector3Int ReadString( ref Utf8JsonReader reader )
		{
			// The encoded byte count bounds the decoded character count, including escaped and segmented input.
			var encodedByteCount = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
			if ( encodedByteCount <= 256 )
			{
				Span<char> buffer = stackalloc char[256];
				var charsWritten = reader.CopyString( buffer );
				if ( Vector3Int.TryParseComponents( buffer[..charsWritten], CultureInfo.InvariantCulture, out var value ) )
				{
					return value;
				}

				return default;
			}

			return Vector3Int.Parse( reader.GetString() );
		}

		public override void Write( Utf8JsonWriter writer, Vector3Int val, JsonSerializerOptions options )
		{
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( null, $"{val.x},{val.y},{val.z}", out var charsWritten ) )
			{
				writer.WriteStringValue( buffer[..charsWritten] );
				return;
			}

			var formatted = $"{val.x},{val.y},{val.z}";
			writer.WriteStringValue( formatted.AsSpan() );
		}

		public override Vector3Int ReadAsPropertyName( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			return ReadString( ref reader );
		}

		public override void WriteAsPropertyName( Utf8JsonWriter writer, Vector3Int value, JsonSerializerOptions options )
		{
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( null, $"{value.x},{value.y},{value.z}", out var charsWritten ) )
			{
				writer.WritePropertyName( buffer[..charsWritten] );
				return;
			}

			var formatted = value.ToString();
			writer.WritePropertyName( formatted.AsSpan() );
		}

		public override bool CanConvert( Type typeToConvert )
		{
			return typeToConvert == typeof( Vector3Int ) || typeToConvert == typeof( string );
		}
	}
}
