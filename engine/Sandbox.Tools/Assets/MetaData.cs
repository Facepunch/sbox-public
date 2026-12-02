using System;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor
{
	/// <summary>
	/// A class to CRUD json files. This should probably be a generic class since it seems
	/// like we might want to do this with stuff other than meta files. But there's no need for
	/// that right now, so lets leave it simple.
	/// </summary>
	public class MetaData
	{
		/// <summary>
		/// File path to the metadata file.
		/// </summary>
		public string FilePath { get; }

		internal MetaData( string sourceFile )
		{
			FilePath = sourceFile;
		}

		/// <summary>
		/// The file's contents as UTF-8 (null when it's missing or isn't valid json), along with the file state it was read from.
		/// Immutable so it can be swapped atomically when assets update in parallel.
		/// </summary>
		sealed record Snapshot( bool Exists, System.DateTime WriteTimeUtc, long Length, byte[] Json );

		Snapshot _snapshot;

		static readonly JsonDocumentOptions DocumentOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

		/// <summary>
		/// Returns the file's contents. They're kept and only read again when the file's write time or length changes, since
		/// assets read their meta many times. Only the text is kept: the editor holds a meta for every asset (tens of
		/// thousands), and a parsed document for each held hundreds of MB. Reads parse it again, a few microseconds.
		/// </summary>
		byte[] Read()
		{
			var info = new System.IO.FileInfo( FilePath );
			var exists = info.Exists;
			var writeTime = exists ? info.LastWriteTimeUtc : default;
			var length = exists ? info.Length : 0;

			var snapshot = _snapshot;
			if ( snapshot is not null && snapshot.Exists == exists && snapshot.WriteTimeUtc == writeTime && snapshot.Length == length )
				return snapshot.Json;

			if ( !exists )
			{
				_snapshot = new Snapshot( false, default, 0, null );
				return null;
			}

			try
			{
				// Through text, which drops a byte order mark and reads other encodings
				var json = System.Text.Encoding.UTF8.GetBytes( System.IO.File.ReadAllText( FilePath ) );

				// Parsed once here so bad json warns once until the file changes
				using ( JsonDocument.Parse( json, DocumentOptions ) ) { }

				_snapshot = new Snapshot( true, writeTime, length, json );
				return json;
			}
			catch ( JsonException e )
			{
				_snapshot = new Snapshot( true, writeTime, length, null );

				Log.Warning( e, $"Couldn't parse '{FilePath}' ({e.Message})" );
				return null;
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Couldn't parse '{FilePath}' ({e.Message})" );
				return null;
			}
		}

		/// <summary>
		/// Parses the file, or null when it's missing or isn't valid json. The caller disposes it: documents rent pooled buffers.
		/// </summary>
		JsonDocument Parse()
		{
			var json = Read();
			return json is null ? null : JsonDocument.Parse( json, DocumentOptions );
		}

		/// <summary>
		/// The value of a top level key in a parsed document, if the root is an object that has it.
		/// </summary>
		static bool TryGetValue( JsonDocument document, string keyName, out JsonElement value )
		{
			value = default;
			return document is not null && document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty( keyName, out value );
		}

		JsonObject StartWrite()
		{
			var o = new JsonNodeOptions { PropertyNameCaseInsensitive = true };

			var json = Read();
			if ( json is null )
				return new JsonObject( o );

			// JsonNode.Parse copies what it needs, unlike JsonObject.Create, which would keep a disposed document. A root that
			// isn't an object throws, as it always has, rather than being written over
			return JsonNode.Parse( json, o, DocumentOptions )?.AsObject() ?? new JsonObject( o );
		}

		void Save( JsonObject obj )
		{
			// Unchanged contents aren't written: a write changes the file's time, which native fingerprints take as
			// the .meta changing, and that recompiles what depends on it
			var bytes = Serialize( obj );
			try
			{
				if ( System.IO.File.Exists( FilePath ) && System.IO.File.ReadAllBytes( FilePath ).AsSpan().SequenceEqual( bytes ) )
					return;
			}
			catch ( System.IO.IOException )
			{
				// Written below, which retries
			}

			const int retries = 10;
			for ( var i = 0; i < retries; i++ )
			{
				try
				{
					System.IO.File.WriteAllBytes( FilePath, bytes );

					_snapshot = null;
					return;
				}
				catch ( System.IO.DirectoryNotFoundException ex )
				{
					// Not a transient failure like a locked file - waiting won't make the folder appear
					Log.Warning( $"Failed to save {FilePath} ({ex.Message})" );
					return;
				}
				catch ( System.IO.IOException ex )
				{
					const int delay = 100;
					Log.Warning( $"Failed to save {FilePath} ({ex.Message}). Retrying in {delay}ms... ({i + 1}/{retries})" );
					System.Threading.Thread.Sleep( delay );
				}
			}
		}

		static byte[] Serialize( JsonObject obj )
		{
			using var stream = new System.IO.MemoryStream();
			using ( var writer = new Utf8JsonWriter( stream, new JsonWriterOptions { Indented = true, SkipValidation = true } ) )
			{
				obj.WriteTo( writer );
			}
			return stream.ToArray();
		}

		public JsonElement? GetElement( string keyName )
		{
			using var document = Parse();
			if ( !TryGetValue( document, keyName, out var value ) )
				return null;

			// A copy of just this value, which outlives the document
			return value.Clone();
		}

		public T Get<T>( string keyName, T defaultValue = default( T ) )
		{
			try
			{
				// Handle errors from Read() as well but only for reading.
				// If we do it for StartSave, we risk losing data..
				using var document = Parse();
				if ( !TryGetValue( document, keyName, out var e ) ) return defaultValue;

				return e.Deserialize<T>( JsonSerializerOptions.Default ) ?? defaultValue;
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"MetaData.Get<{typeof( T )}>( '{keyName}' ) - {e.Message}" );

				// if it was the wrong type, we don't care
				return defaultValue;
			}
		}

		public bool TryGet<T>( string keyName, out T value )
		{
			try
			{
				// Handle errors from Read() as well but only for reading.
				// If we do it for StartSave, we risk losing data..
				using var document = Parse();
				if ( TryGetValue( document, keyName, out var e ) && e.Deserialize<T>( JsonSerializerOptions.Default ) is T result )
				{
					value = result;
					return true;
				}
			}
			catch
			{
				// if it was the wrong type, we don't care
			}

			value = default;
			return false;
		}

		public string GetString( string keyName, string defaultValue = default ) => Get<string>( keyName, defaultValue );
		public bool GetBool( string keyName, bool defaultValue = default ) => Get<bool>( keyName, defaultValue );
		public int GetInt( string keyName, int defaultValue = default ) => Get<int>( keyName, defaultValue );
		public float GetFloat( string keyName, float defaultValue = default ) => Get<float>( keyName, defaultValue );

		/// <summary>
		/// Set a value in the metadata file. If the value is null, the key will be removed.
		/// </summary>
		public void Set<T>( string name, T value )
		{
			var writer = StartWrite();

			if ( writer.ContainsKey( name ) )
				writer.Remove( name );

			if ( value != null )
			{
				var valueNode = JsonSerializer.SerializeToNode( value );
				writer.Add( name, valueNode );
			}

			Save( writer );
		}
	}
}
