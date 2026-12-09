using System.Globalization;
using System.Text.Json.Serialization;

namespace Sandbox.Internal.JsonConvert
{
	internal class RotationConverter : JsonConverter<Rotation>
	{
		public override Rotation Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			if ( reader.TokenType == JsonTokenType.String )
			{
				return ReadString( ref reader );
			}

			if ( reader.TokenType == JsonTokenType.StartArray )
			{
				reader.Read();

				Rotation v = default;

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

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.z = reader.GetSingle();
					reader.Read();
				}

				if ( reader.TokenType == JsonTokenType.Number )
				{
					v.w = reader.GetSingle();
					reader.Read();
				}

				while ( reader.TokenType != JsonTokenType.EndArray )
				{
					reader.Read();
				}

				return v;
			}

			Log.Warning( $"RotationConverter - unable to read from {reader.TokenType}" );

			return default;
		}

		private static Rotation ReadString( ref Utf8JsonReader reader )
		{
			// The encoded byte count bounds the decoded character count, including escaped and segmented input.
			var encodedByteCount = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
			if ( encodedByteCount <= 256 )
			{
				Span<char> buffer = stackalloc char[256];
				var charsWritten = reader.CopyString( buffer );
				if ( Rotation.TryParseComponents( buffer[..charsWritten], CultureInfo.InvariantCulture, out var value ) )
				{
					return value;
				}

				return default;
			}

			return Rotation.Parse( reader.GetString() );
		}

		public override void Write( Utf8JsonWriter writer, Rotation val, JsonSerializerOptions options )
		{
			Span<char> buffer = stackalloc char[128];
			if ( buffer.TryWrite( CultureInfo.InvariantCulture, $"{val.x:G9},{val.y:G9},{val.z:G9},{val.w:G9}", out var charsWritten ) )
			{
				writer.WriteStringValue( buffer[..charsWritten] );
				return;
			}

			var formatted = string.Create( CultureInfo.InvariantCulture, $"{val.x:G9},{val.y:G9},{val.z:G9},{val.w:G9}" );
			writer.WriteStringValue( formatted.AsSpan() );
		}
	}
}
