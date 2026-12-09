
using System.Text.Json.Serialization;

namespace Sandbox.Internal.JsonConvert
{
	internal class Color32Converter : JsonConverter<Color32>
	{
		public override Color32 Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			if ( reader.TokenType == JsonTokenType.String )
			{
				return ReadString( ref reader );
			}

			if ( reader.TokenType == JsonTokenType.StartArray )
			{
				reader.Read();

				Color32 v = Color32.White;

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.r = reader.GetByte();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.g = reader.GetByte();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.b = reader.GetByte();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.a = reader.GetByte();
					reader.Read();
				}

				while ( reader.TokenType != JsonTokenType.EndArray )
				{
					reader.Read();
				}

				return v;
			}

			Log.Warning( $"Color32FromJson - unable to read from {reader.TokenType}" );

			return default;
		}

		private static Color32 ReadString( ref Utf8JsonReader reader )
		{
			// The encoded byte count bounds the decoded character count, including escaped and segmented input.
			var encodedByteCount = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
			if ( encodedByteCount <= 256 )
			{
				Span<char> buffer = stackalloc char[256];
				var charsWritten = reader.CopyString( buffer );
				return Color32.ParseComponents( buffer[..charsWritten] ) ?? Color32.White;
			}

			return Color32.Parse( reader.GetString() ) ?? Color32.White;
		}

		public override void Write( Utf8JsonWriter writer, Color32 val, JsonSerializerOptions options )
		{
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( null, $"{(int)val.r},{(int)val.g},{(int)val.b},{(int)val.a}", out var charsWritten ) )
			{
				writer.WriteStringValue( buffer[..charsWritten] );
				return;
			}

			var formatted = $"{val.r},{val.g},{val.b},{val.a}";
			writer.WriteStringValue( formatted.AsSpan() );
		}
	}
}
