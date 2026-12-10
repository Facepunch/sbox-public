using Facepunch.ActionGraphs;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sandbox.ActionGraphs;

// With scripts disabled, a graph can only name one its source file already loaded into the ambient cache
internal sealed class TrustedGraphConverterFactory( JsonConverterFactory inner ) : JsonConverterFactory
{
	public override bool CanConvert( Type typeToConvert ) => inner.CanConvert( typeToConvert );

	public override JsonConverter CreateConverter( Type typeToConvert, JsonSerializerOptions options )
	{
		return (JsonConverter)Activator.CreateInstance( typeof( Converter<> ).MakeGenericType( typeToConvert ), inner.CreateConverter( typeToConvert, options ) );
	}

	sealed class Converter<T>( JsonConverter<T> inner ) : JsonConverter<T> where T : class
	{
		public override T Read( ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options )
		{
			var current = ActionGraph.SerializationOptions;

			if ( current.DeserializeMode == DeserializeMode.Enabled || current.Cache is not { } cache )
				return inner.Read( ref reader, typeToConvert, options );

			using var document = JsonDocument.ParseValue( ref reader );

			if ( FindCached( document.RootElement, current, cache ) is not { } graph )
			{
				if ( current.DeserializeMode == DeserializeMode.DisabledReturnNull )
					return null;

				throw new Exception( "Script deserialization is disabled in this context." );
			}

			// Read back a reference to the cached graph, so the sent body is never parsed
			var trusted = current with { DeserializeMode = DeserializeMode.Enabled, ForceUpdateCached = false, GuidMap = null };

			byte[] reference;
			using ( ActionGraph.PushSerializationOptions( trusted with { WriteCacheReferences = true } ) )
			{
				reference = JsonSerializer.SerializeToUtf8Bytes( graph, options );
			}

			using ( ActionGraph.PushSerializationOptions( trusted ) )
			{
				var referenceReader = new Utf8JsonReader( reference );
				referenceReader.Read();
				return inner.Read( ref referenceReader, typeToConvert, options );
			}
		}

		static ActionGraph FindCached( JsonElement json, SerializationOptions current, IActionGraphCache cache )
		{
			if ( json.ValueKind != JsonValueKind.Object )
				return null;

			if ( !json.TryGetProperty( "__guid", out var guidElement ) && !json.TryGetProperty( "__ref", out guidElement ) )
				return null;

			if ( !guidElement.TryGetGuid( out var guid ) )
				return null;

			if ( cache.TryGetValue( guid, out var graph ) )
				return graph;

			if ( current.GuidMap is { } map && map.TryGetValue( guid, out var mapped ) && cache.TryGetValue( mapped, out graph ) )
				return graph;

			return null;
		}

		public override void Write( Utf8JsonWriter writer, T value, JsonSerializerOptions options )
		{
			inner.Write( writer, value, options );
		}
	}
}
