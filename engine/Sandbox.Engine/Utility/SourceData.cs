using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Sandbox.Clutter;

namespace Sandbox;

/// <summary>
/// The binary data of a resource, in files beside it. A terrain has one for each of its regions. A scene or prefab has a folder of those
/// for each terrain, a file for each clutter volume, and one for all the meshes. They're in "source" in its data folder, away from what's
/// baked there. Each has the ids of what's in it, which the JSON refers to, so their names only tell people what they are. It used to
/// be one "_d" file, which is read until the resource is next saved.
/// </summary>
internal static class SourceData
{
	internal const string FolderName = "source";
	const string Unfinished = ".new";

	/// <summary>The folder for a resource's data. No other has the same one: hills.my_type's is hills_my.type_data, hills_my.type's is hills_my_type_data.</summary>
	internal static string FolderOf( string path ) =>
		$"{Path.ChangeExtension( path, null )}_{Path.GetExtension( path ).TrimStart( '.' ).Replace( '_', '.' )}_data/{FolderName}".Replace( '\\', '/' );

	/// <summary>The extension of the resource that a file is in the data folder of, going by its path. Null if it isn't in one.</summary>
	internal static string ExtensionFor( string file )
	{
		file = file.Replace( '\\', '/' );
		int end = file.LastIndexOf( $"_data/{FolderName}/", StringComparison.OrdinalIgnoreCase );
		int start = end > 0 ? file.LastIndexOfAny( ['_', '/'], end - 1 ) : -1;
		return start >= 0 && file[start] == '_' ? file[(start + 1)..end].Replace( '.', '_' ) : null;
	}

	// A backup is only there if a save was cut short or didn't have everything, and may be what the JSON refers to
	static bool IsData( string file )
	{
		while ( file.EndsWith( FileTransaction.Backup ) ) file = file[..^FileTransaction.Backup.Length];
		return Path.GetExtension( file ) == ".bin";
	}

	/// <summary>
	/// The files that have a resource's data now. A "_d" file is first, so what's in it is used over another copy unless its id says that it's
	/// damaged: moving it to the folder removes it, so one beside a folder has been put back.
	/// </summary>
	internal static IEnumerable<string> Files( string path )
	{
		if ( File.Exists( path + "_d" ) )
			yield return path + "_d";

		var folder = FolderOf( path );
		if ( Directory.Exists( folder ) )
		{
			foreach ( var file in Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories ).Where( IsData ).Order( StringComparer.Ordinal ) )
				yield return file.Replace( '\\', '/' );
		}
	}

	/// <summary>The files a resource's data should be in, there or not, going by its JSON.</summary>
	internal static IEnumerable<string> ExpectedFiles( string path, string json ) =>
		Plan( json ).Keys.Select( x => $"{FolderOf( path )}/{x}" ).Append( path + "_d" );

	/// <summary>
	/// The data that a resource's JSON refers to in one table, the same however it's split into files. Null if there isn't any.
	/// </summary>
	internal static byte[] Read( string path, string json )
	{
		// As it was when anything was baked from it
		if ( Files( path ).ToArray() is [var file] && file == path + "_d" )
			return File.ReadAllBytes( file );

		// A file that isn't used can be from a version of the resource that someone's gone back from
		if ( Read( path ) is not { } blobs ) return null;
		return BlobDataSerializer.Pack( Plan( json ).Values.SelectMany( x => x ).Distinct().Where( blobs.ContainsKey ).Select( x => (x, blobs[x]) ) );
	}

	/// <summary>Everything in a resource's data files, or null if there aren't any.</summary>
	internal static Dictionary<Guid, byte[]> Read( string path )
	{
		var found = Files( path ).Select( File.ReadAllBytes ).ToArray();
		return found.Length > 0 ? Merge( found ) : null;
	}

	/// <summary>A resource's data in a mounted file system, or null if its source isn't there.</summary>
	internal static Dictionary<Guid, byte[]> Read( BaseFileSystem files, string path )
	{
		var found = Files( files, path ).Select( files.ReadAllBytesArray ).ToArray();
		return found.Length > 0 ? Merge( found ) : null;
	}

	/// <summary>True if a mounted file system has any of a resource's data files.</summary>
	internal static bool IsIn( BaseFileSystem files, string path ) => Files( files, path ).Any();

	static IEnumerable<string> Files( BaseFileSystem files, string path )
	{
		// A path on disk isn't in any
		if ( string.IsNullOrEmpty( path ) || path.Contains( ':' ) ) yield break;

		if ( files.FileExists( path + "_d" ) )
			yield return path + "_d";

		var folder = FolderOf( path );
		if ( files.DirectoryExists( folder ) )
		{
			foreach ( var file in files.FindFile( folder, "*", recursive: true ).Where( IsData ) )
				yield return $"{folder}/{file}";
		}
	}

	static Dictionary<Guid, byte[]> Merge( IEnumerable<byte[]> tables )
	{
		var blobs = new Dictionary<Guid, byte[]>();
		foreach ( var table in tables ) Merge( blobs, BlobDataSerializer.ParseFile( table ) );
		return blobs;
	}

	// A save that was cut short leaves two copies, and either can be damaged
	static void Merge( Dictionary<Guid, byte[]> blobs, Dictionary<Guid, byte[]> others )
	{
		foreach ( var (id, data) in others )
			BlobDataSerializer.AddCopy( blobs, id, data );
	}

	/// <summary>
	/// Saves a resource's JSON with its data. Files whose data hasn't changed aren't touched, and one that may have the only good copy of something
	/// isn't removed. If something can't be written it throws, with the last save's data put back.
	/// </summary>
	/// <param name="path">The resource.</param>
	/// <param name="json">What to write there.</param>
	/// <param name="data">The table of what the JSON refers to. Anything that's not in it, or is damaged there, is kept from the files there now.</param>
	internal static void Write( string path, string json, byte[] data )
	{
		var folder = FolderOf( path );
		var plan = Plan( json, out bool unreadable );
		var blobs = BlobDataSerializer.ParseFile( data );

		bool IsMissing( Guid id ) => !blobs.TryGetValue( id, out var data ) || BlobDataSerializer.IsDamaged( id, data );

		// Saved without having been opened, so it still only has the ids. Or it was opened before its files were repaired
		if ( plan.Values.Any( ids => ids.Any( IsMissing ) ) ) Merge( blobs, Read( path ) ?? [] );

		var missing = unreadable || plan.Values.Any( ids => ids.Any( IsMissing ) );

		// Ids weren't always made from their data. If there's another copy of what has one of those, either could be damaged
		var unsure = plan.Values.SelectMany( x => x ).Where( x => x.Version != 8 ).ToHashSet();
		var others = new List<string>();
		bool HasOther( string file )
		{
			if ( unsure.Count == 0 ) return false;

			try
			{
				if ( BlobDataSerializer.ParseFile( File.ReadAllBytes( file ) ).All( x => !unsure.Contains( x.Key ) || (blobs.TryGetValue( x.Key, out var used ) && x.Value.AsSpan().SequenceEqual( used )) ) ) return false;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
			}

			others.Add( file );
			return true;
		}

		try
		{
			using var files = new FileTransaction();
			var changed = new List<string>();
			foreach ( var (name, ids) in plan )
			{
				var file = $"{folder}/{name}";
				var table = BlobDataSerializer.Pack( ids.Where( blobs.ContainsKey ).Select( x => (x, blobs[x]) ) );
				if ( table is null || IsSame( file, table ) ) continue;

				Directory.CreateDirectory( Path.GetDirectoryName( file ) );
				files.Create( file + Unfinished );
				File.WriteAllBytes( file + Unfinished, table );
				changed.Add( file );
			}

			files.Create( path + Unfinished );
			File.WriteAllText( path + Unfinished, json );

			// The JSON is last, as it's what says which data is used
			foreach ( var file in changed ) files.Move( file + Unfinished, file );
			files.Swap( path + Unfinished, path );

			// If something wasn't found, it might be in what was replaced. It's not in what was saved since then
			files.Keep( x => x.StartsWith( folder ) && ((missing && !x.EndsWith( FileTransaction.Backup + FileTransaction.Backup )) || HasOther( x )) );
		}
		catch
		{
			RemoveEmptyFolders( path );
			throw;
		}

		FileTransaction.TryDelete( path + Unfinished );
		if ( missing )
		{
			Log.Warning( $"Some of the data that '{path}' refers to is missing or can't be read. Nothing has been removed from its data folder." );
			return;
		}

		var used = plan.Keys.Select( x => $"{folder}/{x}" ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		string[] unfinished = Directory.Exists( folder ) ? Directory.GetFiles( folder, "*" + Unfinished, SearchOption.AllDirectories ) : [];
		foreach ( var file in Files( path ).Where( x => !used.Contains( x ) && !others.Contains( x ) && !HasOther( x ) ).Concat( unfinished ).ToArray() )
			FileTransaction.TryDelete( file );

		if ( others.Count > 0 )
			Log.Warning( $"Some of the data that '{path}' refers to was there twice, and not the same. What it doesn't use now is still in '{string.Join( "', '", others )}'. Remove that if the resource is as it should be." );

		RemoveEmptyFolders( path );
	}

	static bool IsSame( string file, byte[] data )
	{
		var info = new FileInfo( file );
		return info.Exists && info.Length == data.Length && File.ReadAllBytes( file ).AsSpan().SequenceEqual( data );
	}

	/// <summary>
	/// A resource's data files, and where they go for one at another path. What's baked isn't in them, as it's referred to by path.
	/// </summary>
	internal static IEnumerable<(string From, string To)> Files( string from, string to ) =>
		Files( from ).Select( x => (x, x == from + "_d" ? to + "_d" : $"{FolderOf( to )}/{x[(FolderOf( from ).Length + 1)..]}") );

	/// <summary>Deletes a resource's data files, other than its "_d" file.</summary>
	internal static void Delete( string path )
	{
		foreach ( var file in Files( path ).Where( x => x != path + "_d" ).ToArray() )
			File.Delete( file );

		RemoveEmptyFolders( path );
	}

	/// <summary>Removes a resource's data folder if there's nothing in it, baked or not.</summary>
	internal static void RemoveEmptyFolders( string path )
	{
		// What's in a folder has a longer path than it has
		var folder = FolderOf( path );
		string[] inside = Directory.Exists( folder ) ? Directory.GetDirectories( folder, "*", SearchOption.AllDirectories ) : [];
		foreach ( var empty in inside.OrderByDescending( x => x.Length ).Append( folder ).Append( Path.GetDirectoryName( folder ) ) )
		{
			if ( !Directory.Exists( empty ) || Directory.EnumerateFileSystemEntries( empty ).Any() ) continue;

			try
			{
				Directory.Delete( empty );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				// It doesn't matter, and nor does what's in it
				return;
			}
		}
	}

	/// <summary>The ids of the data that some JSON refers to.</summary>
	internal static IEnumerable<Guid> References( string json ) => Plan( json ).Values.SelectMany( x => x ).Distinct();

	/// <summary>
	/// What a save that was cut short leaves beside a resource or its data, or null for any other file: the extension of the resource.
	/// </summary>
	internal static string UnfinishedExtensionFor( string file )
	{
		var name = file;
		while ( name.EndsWith( FileTransaction.Backup ) || name.EndsWith( Unfinished ) ) name = Path.ChangeExtension( name, null );
		return name == file ? null : ExtensionFor( file ) ?? Path.GetExtension( name ).TrimStart( '.' );
	}

	/// <summary>
	/// The files for the data that a resource's JSON refers to, by their paths in the folder, and the ids of what goes in each.
	/// </summary>
	static Dictionary<string, SortedSet<Guid>> Plan( string json ) => Plan( json, out _ );

	/// <inheritdoc cref="Plan(string)"/>
	/// <param name="json">The resource's JSON.</param>
	/// <param name="unreadable">Whether a terrain in it doesn't say which data some of its ground is. It could be in any of the files there now.</param>
	static Dictionary<string, SortedSet<Guid>> Plan( string json, out bool unreadable )
	{
		unreadable = false;
		var files = new Dictionary<string, SortedSet<Guid>>( StringComparer.OrdinalIgnoreCase );
		if ( !json.Contains( BlobDataSerializer.ReferenceKey, StringComparison.Ordinal ) && !json.Contains( "\"Maps\"", StringComparison.Ordinal ) ) return files;

		var options = new JsonDocumentOptions { MaxDepth = 512, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
		using var document = JsonDocument.Parse( json, options );
		var instances = new Stack<JsonElement>();
		var named = new Dictionary<string, string>();
		string objectName = null;
		bool anyUnreadable = false;
		Visit( document.RootElement, null, null, "" );
		unreadable = anyUnreadable;
		return files;

		// Whose data it is, and which property of theirs it's in. The object they're on is in objectName
		void Visit( JsonElement json, string type, string id, string property )
		{
			if ( json.ValueKind == JsonValueKind.Array )
			{
				foreach ( var item in json.EnumerateArray() )
					Visit( item, type, id, property );
			}

			// Some keep JSON as text
			if ( json.ValueKind == JsonValueKind.String && CanRefer( json ) )
			{
				try
				{
					using var text = JsonDocument.Parse( json.GetString(), options );
					Visit( text.RootElement, type, id, property );
				}
				catch ( JsonException )
				{
				}
			}

			if ( json.ValueKind != JsonValueKind.Object ) return;

			// A merge can leave it with two
			foreach ( var reference in json.EnumerateObject().Where( x => x.NameEquals( BlobDataSerializer.ReferenceKey ) ) )
			{
				if ( !Guid.TryParse( Text( reference.Value ), out var blob ) || blob == default ) continue;

				var file = FileFor( type, property, () => NameOf( id ) );
				if ( !files.TryGetValue( file, out var ids ) ) files.Add( file, ids = [] );
				ids.Add( blob );
			}

			// A change to a property in a prefab instance, which names its object by its id in the prefab
			JsonElement targetId = default, name = default;
			bool isOverride = json.TryGetProperty( "Target", out var target ) && target.ValueKind == JsonValueKind.Object
				&& target.TryGetProperty( "IdValue", out targetId ) && json.TryGetProperty( "Property", out name );

			var outer = objectName;
			if ( isOverride ) objectName = null;
			if ( json.TryGetProperty( GameObject.JsonKeys.Id, out var own ) )
			{
				id = IdInScene( Text( own ) );
				type = json.TryGetProperty( "__type", out var ownType ) ? Text( ownType ) : null;
				property = "";
				if ( type is null ) objectName = json.TryGetProperty( GameObject.JsonKeys.Name, out var ownName ) ? Text( ownName ) : null;
			}

			bool isInstance = json.TryGetProperty( GameObject.JsonKeys.PrefabIdToInstanceId, out var lookup ) && lookup.ValueKind == JsonValueKind.Object;
			if ( isInstance ) instances.Push( lookup );

			foreach ( var child in json.EnumerateObject() )
			{
				// An override doesn't say which type it's for
				if ( child.NameEquals( "Maps" ) && $"{property}/Maps" == TerrainInScene && (type is null || type == typeof( Terrain ).FullName) ) anyUnreadable |= !HasIds( child.Value );
				if ( !CanRefer( child.Value ) ) continue;

				if ( isOverride && child.NameEquals( "Value" ) ) Visit( child.Value, null, IdInScene( Text( targetId ) ), Text( name ) ?? "" );
				else Visit( child.Value, type, id, property.Length == 0 ? child.Name : $"{property}/{child.Name}" );
			}

			if ( isInstance ) instances.Pop();
			objectName = outer;
		}

		// What to call a component's data: its object's name, and its id too if another has that. Null if it hasn't an id
		string NameOf( string id )
		{
			if ( !Guid.TryParse( id, out var guid ) ) return null;

			var name = FileName( objectName );
			if ( name is null ) return guid.ToShortHash();
			if ( named.TryAdd( name, id ) || named[name] == id ) return name;
			return $"{name}-{guid.ToShortHash()}";
		}

		static bool CanRefer( JsonElement json ) => json.ValueKind is JsonValueKind.Object or JsonValueKind.Array
			|| json.ValueKind == JsonValueKind.String && JsonMarshal.GetRawUtf8Value( json ).IndexOf( "$blob"u8 ) >= 0;

		string IdInScene( string id )
		{
			foreach ( var lookup in instances )
			{
				if ( id is not null && lookup.TryGetProperty( id, out var mapped ) ) id = Text( mapped );
			}

			return id;
		}

		// Whether a terrain's maps have the id of their data: each region's, or the whole maps' of an older engine. New ones can have none
		static bool HasIds( JsonElement maps ) => maps.ValueKind == JsonValueKind.Null || HasId( maps ) || maps.ValueKind == JsonValueKind.Object && maps.EnumerateObject().All( x => HasId( x.Value ) );
		static bool HasId( JsonElement data ) => data.ValueKind == JsonValueKind.Object && data.EnumerateObject().Where( x => x.NameEquals( BlobDataSerializer.ReferenceKey ) ).ToArray() is [var id]
			&& Guid.TryParse( Text( id.Value ), out var guid ) && guid != default;

		// Components can have JSON of their own in here, in any shape
		static string Text( JsonElement json ) => json.ValueKind == JsonValueKind.String ? json.GetString() : null;
	}

	// An object's name as a file's or a folder's on any system. Null if there's nothing left of it
	static string FileName( string name )
	{
		const int longest = 40;
		var letters = (name ?? "").ToLowerInvariant().Select( x => char.IsAsciiLetterOrDigit( x ) || x == '_' ? x : '-' ).ToArray();
		name = string.Join( '-', new string( letters ).Split( '-', StringSplitOptions.RemoveEmptyEntries ) );
		if ( name.Length > longest ) name = name[..longest].TrimEnd( '-' );

		// Windows has devices by these names everywhere
		bool device = name is "con" or "prn" or "aux" or "nul" || name.Length == 4 && name[..3] is "com" or "lpt";
		return device || !name.Any( char.IsAsciiLetterOrDigit ) ? null : name;
	}

	const string TerrainInScene = "Storage/data/Maps";

	// Meshes are too many and too small for files of their own. Neither this nor the names matter to reading them
	static string FileFor( string type, string property, Func<string> name )
	{
		// A terrain has data for each region, or all together if an older engine saved it and it can't be found
		if ( property == "Maps" ) return "terrain.bin";
		if ( property.StartsWith( "Maps/" ) ) return $"{FileName( property[5..] ) ?? "terrain"}.bin";

		if ( property == TerrainInScene && name() is { } whole ) return $"terrain/{whole}.bin";
		if ( property.StartsWith( TerrainInScene + "/" ) && name() is { } terrain ) return $"terrain/{terrain}/{FileName( property[(TerrainInScene.Length + 1)..] ) ?? "terrain"}.bin";
		if ( type == typeof( ClutterComponent ).FullName && name() is { } volume ) return $"clutter/{volume}.bin";
		if ( property.EndsWith( $"{typeof( ClutterGridSystem ).FullName}/{nameof( ClutterGridSystem.Storage )}" ) ) return "clutter/painted.bin";
		return property == "Mesh/Data" ? "meshes.bin" : "data.bin";
	}
}
