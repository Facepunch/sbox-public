
using System.Globalization;
using System.Text.Json.Serialization;

namespace Sandbox.Internal.JsonConvert
{
	internal class ColorConverter : JsonConverter<Color>
	{
		public override Color Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			if ( reader.TokenType == JsonTokenType.String )
			{
				return ReadString( ref reader );
			}

			if ( reader.TokenType == JsonTokenType.StartArray )
			{
				reader.Read();

				Color v = Color.White;

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.r = reader.GetSingle();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.g = reader.GetSingle();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.b = reader.GetSingle();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.a = reader.GetSingle();
					reader.Read();
				}

				while ( reader.TokenType != JsonTokenType.EndArray )
				{
					reader.Read();
				}

				return v;
			}

			Log.Warning( $"ColorFromJson - unable to read from {reader.TokenType}" );

			return default;
		}

		private static Color ReadString( ref Utf8JsonReader reader )
		{
			// The encoded byte count bounds the decoded character count, including escaped and segmented input.
			var encodedByteCount = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
			if ( encodedByteCount <= 256 )
			{
				Span<char> buffer = stackalloc char[256];
				var charsWritten = reader.CopyString( buffer );
				if ( Vector4.TryParseComponents( buffer[..charsWritten], CultureInfo.InvariantCulture, out var value ) )
				{
					return value;
				}

				return default;
			}

			return Vector4.Parse( reader.GetString() );
		}

		public override void Write( Utf8JsonWriter writer, Color val, JsonSerializerOptions options )
		{
			// Read back with the invariant culture, a comma decimal separator would split every component in two
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( CultureInfo.InvariantCulture, $"{val.r:0.#####},{val.g:0.#####},{val.b:0.#####},{val.a:0.#####}", out var charsWritten ) )
			{
				writer.WriteStringValue( buffer[..charsWritten] );
				return;
			}

			var formatted = string.Create( CultureInfo.InvariantCulture, $"{val.r:0.#####},{val.g:0.#####},{val.b:0.#####},{val.a:0.#####}" );
			writer.WriteStringValue( formatted.AsSpan() );
		}
	}
}
