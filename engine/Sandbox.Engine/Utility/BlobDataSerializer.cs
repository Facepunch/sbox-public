using System.Buffers.Binary;
using System.IO;
using System.Text.Json.Nodes;
using Sandbox.Hashing;
using Sandbox.Utility;

namespace Sandbox;

/// <summary>
/// Manages binary blobs during JSON serialization with support for nested contexts.
/// </summary>
internal static class BlobDataSerializer
{
	public const string CompiledBlobName = "DBLOB";

	private const int DefaultStreamSize = 4096;
	private const int HeaderSize = 8;
	private const int TocEntrySize = 32;

	internal readonly record struct RegisteredBlob( BlobData Blob, byte[] Data );

	private static BlobContext _current;
	[ThreadStatic] private static bool _inline;

	/// <summary>File data or self-contained JSON (including both sides of a prefab diff), not a transient copy.</summary>
	internal static bool IsPersistent => _current?.ForFile ?? _inline;

	/// <summary>
	/// Indicates whether a blob context is currently active.
	/// </summary>
	internal static bool IsActive => _current != null;

	/// <summary>
	/// Registers a <see cref="BlobData"/> instance for serialization in the current blob context.
	/// Returns a <see cref="Guid"/> that can be used to reference the blob in JSON.
	/// If no blob context is active to hold its data, that's <paramref name="inline"/>, to go in the JSON with the reference.
	/// Returns <see cref="Guid.Empty"/> for data that doesn't go in a prefab, see <see cref="BlobData.InWorldSpace"/>, and for none.
	/// Called automatically by <see cref="BinaryConvert"/> during JSON serialization.
	/// </summary>
	internal static Guid RegisterBlob( BlobData blob, out byte[] inline )
	{
		inline = null;
		if ( blob.MissingId is { } missing )
		{
			if ( blob.MissingData is not { } found ) return missing;

			// A file may have had it put right since. If its id isn't made from its data, this would be written over that
			if ( _current is { ForFile: true, KeepStored: false } && missing.Version != 8 ) return missing;

			if ( _current is null ) inline = found;
			else if ( Needs( missing ) ) _current.Blobs[missing] = new RegisteredBlob( null, found );
			return missing;
		}

		if ( IsPersistent && blob.IsEmpty || _current is null && _inline && blob.InWorldSpace )
			return Guid.Empty;

		// The id is derived from the serialized content, so unchanged data always produces
		// the same id - repeated saves stay byte-identical and identical blobs deduplicate.
		// An unchanged blob that kept its bytes is taken as those, a terrain's maps aren't compressed again each time.
		Guid guid;
		byte[] data;

		var kept = !blob.ReferenceOnly || _current?.Sources is not null ? blob.Unchanged : null;
		if ( IsOutdated( kept?.Data, blob ) ) kept = null;
		if ( kept is not null && _current?.TryReference( kept.Id ) == true )
			return kept.Id;

		if ( kept?.Data is not null )
		{
			(guid, data) = (kept.Id, kept.Data);
		}
		else
		{
			data = SerializeBlob( blob );
			guid = DeriveContentGuid( data );
			if ( !blob.ReferenceOnly ) blob.Keep( guid, data );
			if ( _current?.TryReference( guid ) == true ) return guid;
		}

		if ( _current is null ) inline = data;
		else _current.Blobs[guid] = new RegisteredBlob( blob, data );
		return guid;
	}

	private static int VersionOf( byte[] data ) => data.Length < sizeof( int ) ? 0 : BinaryPrimitives.ReadInt32LittleEndian( data );

	/// <summary>Whether what's being written should be brought up to date. Copies and snapshots can have data as it was stored.</summary>
	internal static bool IsForSaving => IsPersistent && _current is not { KeepStored: true };

	private static bool IsOutdated( byte[] data, BlobData blob ) => data is not null && IsForSaving && VersionOf( data ) < blob.Version;

	/// <summary>
	/// Serialize a blob to its binary payload: version prefix followed by the blob data.
	/// </summary>
	private static byte[] SerializeBlob( BlobData blob )
	{
		// Never loaded: its stored bytes are its serialization, no deserialize/serialize round trip
		if ( blob.PendingData is { } pending && !IsOutdated( pending, blob ) )
			return pending;

		var stream = ByteStream.Create( DefaultStreamSize );
		try
		{
			stream.Write( blob.Version );
			var writer = new BlobData.Writer { Stream = stream };
			blob.Serialize( ref writer );
			stream = writer.Stream;
			return stream.ToArray();
		}
		finally
		{
			stream.Dispose();
		}
	}

	/// <summary>
	/// Deterministically derive a blob id from its content, marked as an
	/// RFC 4122 version 8 (custom) guid so derived ids are well formed.
	/// </summary>
	internal static Guid DeriveContentGuid( ReadOnlySpan<byte> data )
	{
		Span<byte> derived = stackalloc byte[16];
		BinaryPrimitives.WriteUInt64LittleEndian( derived[..8], XxHash3.HashToUInt64( data ) );
		BinaryPrimitives.WriteUInt64LittleEndian( derived[8..], XxHash3.HashToUInt64( data, seed: 0x5bd1e9955bd1e995 ) );

		derived[7] = (byte)((derived[7] & 0x0F) | 0x80);
		derived[8] = (byte)((derived[8] & 0x3F) | 0x80);

		return new Guid( derived );
	}

	/// <summary>Whether data isn't what its id was made from. Ids weren't always made from it, and those can't tell.</summary>
	internal static bool IsDamaged( Guid id, byte[] data ) => id.Version == 8 && DeriveContentGuid( data ) != id;

	/// <summary>Add another copy of some data. It's used if there's none yet, or the one there is damaged.</summary>
	internal static void AddCopy( Dictionary<Guid, byte[]> blobs, Guid id, byte[] data )
	{
		if ( !blobs.TryAdd( id, data ) && IsDamaged( id, blobs[id] ) ) blobs[id] = data;
	}

	/// <summary>
	/// The blob a reference is to, from <paramref name="blobData"/> if the JSON had its data and from the current context if not.
	/// </summary>
	internal static BlobData ReadBlob( Guid guid, Type expectedType, byte[] blobData = null )
	{
		if ( guid == Guid.Empty )
			return null;

		bool fromFile = false;
		if ( blobData is null )
		{
			if ( _current == null )
				return null;

			// A live writer may have changed since capture.
			if ( _current.Blobs.TryGetValue( guid, out var registeredBlob ) && registeredBlob.Blob is { ReferenceOnly: false } live )
				return live;

			fromFile = _current.FromFile && registeredBlob.Data is null;
			blobData = _current.Find( guid );
			if ( blobData is null )
			{
				_current.WarnMissing( guid );
				return null;
			}
		}

		if ( Activator.CreateInstance( expectedType ) is not BlobData instance )
			return null;

		if ( instance.Refuses( guid, blobData ) )
			throw new InvalidDataException( $"Blob {guid} is damaged" );

		if ( !instance.TryDeferLoad( blobData ) )
			LoadInto( instance, blobData );

		// Its bytes as stored, under the id the file has them by, unless their version is too old to keep
		if ( instance.Keeps( VersionOf( blobData ) ) )
		{
			if ( !instance.ReferenceOnly ) instance.Keep( guid, blobData );
			else if ( fromFile ) instance.Keep( guid, null );
		}

		return instance;
	}

	/// <summary>
	/// Deserialize stored blob data (version prefix + payload) into <paramref name="instance"/>,
	/// upgrading it if it's an older version.
	/// </summary>
	internal static void LoadInto( BlobData instance, byte[] blobData )
	{
		var stream = ByteStream.CreateReader( blobData );
		try
		{
			int dataVersion = stream.Read<int>();
			var reader = new BlobData.Reader { Stream = stream, DataVersion = dataVersion };

			if ( dataVersion < instance.Version )
				instance.Upgrade( ref reader, dataVersion );
			else
				instance.Deserialize( ref reader );
		}
		finally
		{
			stream.Dispose();
		}
	}

	internal readonly record struct CapturedBlob( Guid Id, int Version, byte[] Data );

	private static CapturedBlob[] CaptureBlobs( Dictionary<Guid, RegisteredBlob> blobs ) =>
		blobs.Select( x => new CapturedBlob( x.Key, VersionOf( x.Value.Data ), x.Value.Data ) ).ToArray();

	private static byte[] GetBlobData( Dictionary<Guid, RegisteredBlob> blobs ) => PackBlobs( CaptureBlobs( blobs ) );
	internal static byte[] Pack( IEnumerable<(Guid Id, byte[] Data)> blobs ) => PackBlobs( blobs.Select( x => new CapturedBlob( x.Id, VersionOf( x.Data ), x.Data ) ).ToArray() );
	internal static byte[] PackBlobs( CapturedBlob[] blobs )
	{
		if ( blobs == null || blobs.Length == 0 )
			return null;

		// Canonical order so unchanged content always produces byte-identical output,
		// independent of registration order or dictionary enumeration details
		var ordered = blobs.OrderBy( x => x.Id ).ToArray();

		long offset = HeaderSize + blobs.Length * TocEntrySize;

		long totalSize = offset;
		foreach ( var kvp in ordered )
			totalSize += kvp.Data.Length;

		if ( totalSize > Array.MaxLength )
			throw new InvalidOperationException( $"{blobs.Length} blobs are {totalSize} bytes together, which is too much for a file" );

		var outputStream = ByteStream.Create( (int)totalSize );
		try
		{
			outputStream.Write( 1 );
			outputStream.Write( blobs.Length );

			foreach ( var kvp in ordered )
			{
				outputStream.Write( kvp.Id.ToByteArray() );
				outputStream.Write( kvp.Version );
				outputStream.Write( offset );
				outputStream.Write( kvp.Data.Length );
				offset += kvp.Data.Length;
			}

			foreach ( var kvp in ordered )
			{
				outputStream.Write( kvp.Data );
			}

			return outputStream.ToArray();
		}
		finally
		{
			outputStream.Dispose();
		}
	}

	internal static Dictionary<Guid, byte[]> ParseFile( ReadOnlySpan<byte> data )
	{
		var result = new Dictionary<Guid, byte[]>();
		if ( data.Length == 0 ) return result;

		try
		{
			var stream = ByteStream.CreateReader( data );
			try
			{
				int version = stream.Read<int>();
				if ( version != 1 ) return result;

				int count = stream.Read<int>();
				if ( count < 0 || count > stream.ReadRemaining / TocEntrySize )
					throw new InvalidDataException( $"{count} blobs don't fit in {data.Length} bytes" );

				var toc = new List<(Guid guid, long offset, int size)>( count );

				for ( int i = 0; i < count; i++ )
				{
					var guid = stream.Read<Guid>();
					stream.Read<int>();
					long blobOffset = stream.Read<long>();
					int size = stream.Read<int>();
					toc.Add( (guid, blobOffset, size) );
				}

				// They're stored one after another, so together they're no bigger than what's left. Entries that share
				// bytes would each get a copy.
				var room = stream.ReadRemaining;
				int damaged = 0;

				foreach ( var (guid, blobOffset, size) in toc )
				{
					// Cut short, so it isn't what the id is of
					if ( size < 0 || size > room || blobOffset < 0 || blobOffset > data.Length - size )
					{
						damaged++;
						continue;
					}

					room -= size;
					stream.Position = (int)blobOffset;
					var buffer = new byte[size];
					stream.Read( buffer, 0, size );
					result[guid] = buffer;
				}

				// Once, as whoever wrote it says how many there are
				if ( damaged > 0 ) Log.Warning( $"{damaged} of {count} blobs are damaged" );
			}
			finally
			{
				stream.Dispose();
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Failed to parse blob data" );
		}

		return result;
	}

	/// <summary>
	/// Create a blob serialization context for capturing blobs.
	/// With <paramref name="referenceMounted"/>, blobs that are in a mounted file are left out and
	/// the file is listed in <see cref="BlobContext.Sources"/> for the reader to load them from.
	/// </summary>
	/// <param name="referenceMounted">Reference blobs already present in mounted files.</param>
	/// <param name="forFile">Write persistent data rather than a temporary snapshot.</param>
	/// <param name="keepStored">Leave data stored in an older version as it is, for a file that's never written.</param>
	public static BlobContext Capture( bool referenceMounted = false, bool forFile = false, bool keepStored = false )
	{
		var context = new BlobContext( _current ) { Sources = referenceMounted ? [] : null, ForFile = forFile, KeepStored = keepStored };
		_current = context;
		return context;
	}

	/// <summary>
	/// Temporarily suppresses any active blob context, forcing nested serialization to write
	/// self-contained (inline) data instead of referencing an ambient context by guid.
	/// Use this when producing JSON that must remain valid outside the current context's lifetime,
	/// e.g. a diff patch that's cached and reapplied long after the context that created it is gone.
	/// </summary>
	internal static IDisposable Suppress()
	{
		var previous = (_current, _inline);
		_current = null;
		_inline = true;
		return DisposeAction.Create( () => (_current, _inline) = previous );
	}

	/// <summary>
	/// Moves the data of the blobs in <paramref name="json"/> that have it with them to the current context, as if they had
	/// been written while it was active. False if there weren't any.
	/// </summary>
	internal static bool CaptureInline( JsonNode json )
	{
		bool any = false;
		foreach ( var (blob, id) in References( json ).ToArray() )
		{
			if ( blob[InlineKey] is not { } inline ) continue;

			if ( Needs( id ) )
				_current.Blobs[id] = new RegisteredBlob( null, BinaryConvert.ReadInline( inline ) );

			blob.Remove( InlineKey );
			any = true;
		}

		return any;
	}

	// Whether the current context could use a copy of some data: it has none, or the one it has is damaged
	private static bool Needs( Guid id ) => !_current.TryReference( id ) && (!_current.Blobs.TryGetValue( id, out var other ) || IsDamaged( id, other.Data ));

	/// <summary>
	/// Puts the current context's data in <paramref name="json"/> with the references to it, for JSON that's read again once the
	/// context is gone. See <see cref="Suppress"/>.
	/// </summary>
	internal static void MakeInline( JsonNode json )
	{
		if ( _current is not { MayHaveData: true } )
			return;

		foreach ( var (blob, id) in References( json ).ToArray() )
		{
			if ( !blob.ContainsKey( InlineKey ) && _current.Find( id ) is { } data )
				blob[InlineKey] = BinaryConvert.WriteInline( data );
		}
	}

	/// <summary>
	/// The data of everything that <paramref name="json"/> refers to, by id, for something that keeps the JSON until later. Null if
	/// there isn't any. What's in the JSON itself is taken out of it.
	/// </summary>
	internal static Dictionary<Guid, byte[]> Detach( ref JsonObject json )
	{
		var text = json.ToJsonString();
		if ( !text.Contains( ReferenceKey, StringComparison.Ordinal ) ) return null;

		// It's still somebody else's
		json = (JsonObject)json.DeepClone();
		var source = _current;
		Dictionary<Guid, byte[]> data;
		using ( var inline = Capture() )
		{
			CaptureInline( json );
			data = inline.Blobs.ToDictionary( x => x.Key, x => x.Value.Data );
		}

		foreach ( var id in SourceData.References( text ) )
		{
			if ( source?.Find( id ) is { } found ) AddCopy( data, id, found );
		}

		return data.Count > 0 ? data : null;
	}

	/// <summary>Adds data from <see cref="Detach"/> to the current context, or to its JSON if there isn't one.</summary>
	internal static void Attach( JsonObject json, Dictionary<Guid, byte[]> data )
	{
		if ( _current is not null )
		{
			foreach ( var (id, bytes) in data )
			{
				if ( Needs( id ) ) _current.Blobs[id] = new RegisteredBlob( null, bytes );
			}

			return;
		}

		foreach ( var (blob, id) in References( json ).ToArray() )
		{
			if ( data.TryGetValue( id, out var bytes ) ) blob[InlineKey] = BinaryConvert.WriteInline( bytes );
		}
	}

	internal const string ReferenceKey = "$blob", InlineKey = "$data";

	private static IEnumerable<(JsonObject Blob, Guid Id)> References( JsonNode json )
	{
		var inside = json switch
		{
			JsonObject obj => PropertiesOf( obj ).SelectMany( x => References( x.Value ) ),
			JsonArray array => array.SelectMany( References ),
			_ => []
		};

		return json is JsonObject blob && IdOf( blob ) is { } id ? inside.Prepend( (blob, id) ) : inside;
	}

	/// <summary>The id of the data that some JSON refers to. Null if it doesn't refer to any.</summary>
	internal static Guid? IdOf( JsonNode json ) =>
		PropertiesOf( json as JsonObject ).FirstOrDefault( x => x.Key == ReferenceKey ).Value is JsonValue value && Guid.TryParse( value.ToString(), out var id ) ? id : null;

	/// <summary>What's in an object. Nothing if it has a name twice, as a merge can leave it with: it can still be written as it was, but not read.</summary>
	internal static KeyValuePair<string, JsonNode>[] PropertiesOf( JsonObject json )
	{
		try
		{
			return json is null ? [] : [.. json];
		}
		catch ( ArgumentException )
		{
			return [];
		}
	}

	/// <summary>
	/// Load blob data from memory if available, otherwise from file path.
	/// </summary>
	public static BlobContext Load( byte[] data, string filePath )
	{
		return data != null ? LoadFromMemory( data ) : LoadFrom( filePath );
	}

	/// <summary>
	/// Create a blob deserialization context from in-memory data, plus the blobs of the mounted
	/// files in <paramref name="sources"/> - see <see cref="BlobContext.Sources"/>.
	/// </summary>
	public static BlobContext LoadFromMemory( ReadOnlySpan<byte> data, List<string> sources = null )
	{
		var binaryData = data.Length > 0 ? ParseFile( data ) : null;
		List<string> loaded = null;

		foreach ( var source in sources ?? [] )
		{
			// The path comes from the host: only ever look for it in the mounted filesystems.
			if ( ResolveBlobData( source, mountedOnly: true ) is not { } mounted )
			{
				Log.Warning( $"Blob source '{source}' isn't mounted" );
				continue;
			}

			binaryData ??= new();
			foreach ( var blob in mounted )
				AddCopy( binaryData, blob.Key, blob.Value );

			loaded ??= [];
			loaded.Add( source );
		}

		var context = new BlobContext( _current, binaryData ) { LoadedSources = loaded };
		_current = context;
		return context;
	}

	/// <summary>
	/// Create a blob deserialization context from blob data stored on a json object
	/// by <see cref="BlobContext.SaveTo( JsonNode )"/>.
	/// </summary>
	internal static BlobContext LoadFrom( JsonNode json )
	{
		byte[] data = null;

		if ( json?["__blobdata"]?.GetValue<string>() is string base64 )
			data = Convert.FromBase64String( base64 );

		return LoadFromMemory( data );
	}

	/// <summary>
	/// Create a blob deserialization context from a file.
	/// </summary>
	public static BlobContext LoadFrom( string filePath )
	{
		// Most resources have no blobs, so only go looking for the blob data once something asks for it.
		var context = new BlobContext( _current, () => ResolveBlobData( filePath ) );
		_current = context;
		return context;
	}

	/// <summary>
	/// Finds and parses the blob table for a resource, searching all relevant filesystems and file variations.
	/// Checks both its source data and compiled "_c" files, with disk fallback if needed (for published resources).
	/// </summary>
	private static Dictionary<Guid, byte[]> ResolveBlobData( string filePath, bool mountedOnly = false )
	{
		if ( string.IsNullOrEmpty( filePath ) )
			return null;

		if ( filePath.EndsWith( "_c" ) )
			filePath = filePath[..^2];

		var compiledPath = filePath + "_c";

		ReadOnlySpan<BaseFileSystem> filesystems =
		[
			FileSystem.Mounted,
			PackageManager.MountedFileSystem,
		];

		foreach ( var fs in filesystems )
		{
			if ( fs is null )
				continue;

			if ( SourceData.Read( fs, filePath ) is { } source )
				return Remember( filePath, source );

			// Otherwise pull the compiled blob block out of the compiled resource.
			if ( fs.FileExists( compiledPath ) )
			{
				var blockData = Game.Resources.ReadCompiledResourceBlock( CompiledBlobName, fs.ReadAllBytes( compiledPath ) );
				if ( blockData != null )
					return Remember( filePath, ParseFile( blockData ) );
			}
		}

		if ( mountedOnly )
			return null;

		// Final fallback: loose data on raw disk (e.g. freshly saved in the editor and not
		// yet visible through a mounted filesystem).
		return SourceData.Read( filePath );
	}

	private static Dictionary<Guid, byte[]> Remember( string filePath, Dictionary<Guid, byte[]> blobs )
	{
		foreach ( var id in blobs.Keys )
			Game.Resources.BlobFiles[id] = filePath;

		return blobs;
	}

	private static bool IsMounted( string filePath )
	{
		return Exists( FileSystem.Mounted ) || Exists( PackageManager.MountedFileSystem );

		bool Exists( BaseFileSystem fs ) => fs is not null && (fs.FileExists( filePath + "_c" ) || SourceData.IsIn( fs, filePath ));
	}

	/// <summary>
	/// A disposable context for blob serialization/deserialization.
	/// </summary>
	public sealed class BlobContext : IDisposable
	{
		internal readonly Dictionary<Guid, RegisteredBlob> Blobs;
		private Dictionary<Guid, byte[]> _binaryData;
		private Func<Dictionary<Guid, byte[]>> _resolveBinaryData;
		private readonly BlobContext _previous;

		internal bool ForFile { get; init; }
		internal bool KeepStored { get; init; }
		internal bool FromFile => _resolveBinaryData is not null;
		internal Dictionary<Guid, byte[]> BinaryData => _binaryData ??= _resolveBinaryData?.Invoke() ?? new();

		/// <summary>False if there's nothing to find here, without going looking for the file.</summary>
		internal bool MayHaveData => _binaryData is not { Count: 0 } || Blobs.Count > 0;

		internal byte[] Find( Guid id ) => Blobs.TryGetValue( id, out var blob ) ? blob.Data : BinaryData.GetValueOrDefault( id );

		/// <summary>
		/// The mounted files holding the blobs this capture left out. Null unless capturing with referenceMounted.
		/// </summary>
		internal List<string> Sources { get; init; }

		/// <summary>
		/// The mounted files this context read blobs from, on top of its own data. Null unless loaded with sources.
		/// </summary>
		internal List<string> LoadedSources { get; init; }

		private bool _warnedMissing;

		/// <summary>
		/// True if this capture leaves the blob out, because a file that's still mounted has it.
		/// </summary>
		internal bool TryReference( Guid id )
		{
			if ( Sources is null || !Game.Resources.BlobFiles.TryGetValue( id, out var source ) )
				return false;

			if ( Sources.Contains( source ) )
				return true;

			if ( !IsMounted( source ) )
				return false;

			Sources.Add( source );
			return true;
		}

		/// <summary>
		/// A blob the sender left out isn't in the files it named, so our copy of one differs from theirs.
		/// </summary>
		internal void WarnMissing( Guid id )
		{
			if ( _warnedMissing || LoadedSources is null )
				return;

			_warnedMissing = true;
			Log.Warning( $"Blob {id} wasn't sent and isn't in '{string.Join( "', '", LoadedSources )}' - a mounted file doesn't match the sender's" );
		}

		internal BlobContext( BlobContext previous, Dictionary<Guid, byte[]> binaryData = null )
		{
			Blobs = new();
			_binaryData = binaryData ?? new();
			_previous = previous;
		}

		internal BlobContext( BlobContext previous, Func<Dictionary<Guid, byte[]>> resolveBinaryData )
		{
			Blobs = new();
			_resolveBinaryData = resolveBinaryData;
			_previous = previous;
		}

		public byte[] ToByteArray() => GetBlobData( Blobs );

		internal CapturedBlob[] Detach() => CaptureBlobs( Blobs );

		/// <summary>
		/// Merge extra serialized blob data into this open context, so separately-captured blobs
		/// stay readable through one deferred deserialize pass.
		/// </summary>
		internal void Load( ReadOnlySpan<byte> data )
		{
			if ( data.Length == 0 ) return;

			foreach ( var kvp in ParseFile( data ) )
				AddCopy( BinaryData, kvp.Key, kvp.Value );
		}

		/// <summary>
		/// Merge blob data stored on a json object by <see cref="SaveTo( JsonNode )"/> into this open context.
		/// </summary>
		internal void LoadFrom( JsonNode json )
		{
			if ( json?["__blobdata"]?.GetValue<string>() is string base64 )
				Load( Convert.FromBase64String( base64 ) );
		}

		/// <summary>
		/// Store the captured blob data on a json object, so it travels with it.
		/// </summary>
		internal bool SaveTo( JsonNode json )
		{
			if ( json is not JsonObject jso ) return false;

			var data = GetBlobData( Blobs );
			if ( data == null || data.Length == 0 ) return false;

			jso["__blobdata"] = Convert.ToBase64String( data );
			return true;
		}

		public void Dispose() => _current = _previous;
	}
}
