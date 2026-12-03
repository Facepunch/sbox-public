using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace Editor;

/// <summary>
/// Collects the authoring files rooted at a single project Assets or Editor subfolder.
/// </summary>
public sealed class AssetPackContent
{
	/// <summary>
	/// Whether this pack targets project Assets or Editor files.
	/// </summary>
	public AssetPackKind Kind { get; }

	/// <summary>
	/// The content shown in Files and staged for Steam.
	/// </summary>
	public WorkshopContent Content { get; }

	/// <summary>
	/// An input outside the pack or missing from disk, together with the staged asset that references it.
	/// </summary>
	public sealed record MissingInput( string Owner, string Path );

	readonly SortedSet<MissingInput> missing = new( Comparer<MissingInput>.Create( ( a, b ) =>
	{
		var owner = StringComparer.OrdinalIgnoreCase.Compare( a.Owner, b.Owner );
		return owner != 0 ? owner : StringComparer.OrdinalIgnoreCase.Compare( a.Path, b.Path );
	} ) );

	/// <summary>
	/// Known inputs which are missing or outside the selected folder.
	/// </summary>
	public IReadOnlyCollection<MissingInput> MissingInputs => missing;

	AssetPackContent( string rootDirectory, AssetPackKind kind )
	{
		Kind = kind;
		Content = new() { SourceRoot = rootDirectory };
	}

	internal static bool IsLocalPath( string root, string path )
	{
		var relative = Path.GetRelativePath( root, path ).Replace( '\\', '/' );
		if ( relative is "." or ".." || relative.StartsWith( "../" ) || Path.IsPathRooted( relative ) )
			return false;

		var current = root;
		foreach ( var part in relative.Split( '/' ).Prepend( "." ) )
		{
			current = Path.Combine( current, part );
			if ( (File.GetAttributes( current ) & FileAttributes.ReparsePoint) != 0 )
				return false;
		}

		return true;
	}

	/// <summary>
	/// Whether this directory can be published from the current project's asset browser.
	/// </summary>
	public static bool CanPublish( string rootDirectory, string folder, AssetPackKind kind = AssetPackKind.AssetPack )
	{
		return !string.IsNullOrEmpty( rootDirectory ) && Directory.Exists( folder ) && IsLocalPath( rootDirectory, folder )
			&& !Path.GetRelativePath( rootDirectory, folder ).Replace( '\\', '/' ).Split( '/' ).Any( name => IgnoreDirectory( name, kind ) );
	}

	static readonly HashSet<string> IgnoredDirectories = new( StringComparer.OrdinalIgnoreCase )
	{
		".git", ".sbox", ".source2", ".mayaSwatches", "_toolsettings", "__pycache__"
	};

	static readonly HashSet<string> IgnoredEditorDirectories = new( StringComparer.OrdinalIgnoreCase )
	{
		"obj", "bin"
	};

	static bool IgnoreDirectory( string name, AssetPackKind kind )
		=> IgnoredDirectories.Contains( name )
		|| name.EndsWith( "_bakeresourcecache", StringComparison.OrdinalIgnoreCase )
		|| (kind == AssetPackKind.EditorPack && IgnoredEditorDirectories.Contains( name ));

	static bool IgnoreFile( string name )
	{
		return name.ToLowerInvariant() switch
		{
			".ds_store" or "desktop.ini" or "thumbs.db" => true,
			var n => n.EndsWith( ".autosave" ) || n.EndsWith( ".vmap_autosave" ) || n.EndsWith( ".bak" )
				|| n.EndsWith( ".los" ) || n.EndsWith( "_bakeresourcecache.vpk" ) || n.EndsWith( "#local.json" )
		};
	}

	/// <summary>
	/// Reads the directory and asset registry without compiling assets or contacting Steam.
	/// </summary>
	public static async Task<AssetPackContent> PrepareAsync( string rootDirectory, string folder, CancellationToken cancel = default, AssetPackKind kind = AssetPackKind.AssetPack )
	{
		var rootFolder = kind.RootFolder();
		if ( !CanPublish( rootDirectory, folder, kind ) )
			throw new IOException( $"Select a project folder beneath {rootFolder}." );

		var pack = new AssetPackContent( rootDirectory, kind );
		var root = Path.GetRelativePath( rootDirectory, folder ).Replace( '\\', '/' );
		var directories = new Stack<string>();
		directories.Push( folder );
		var reviewed = new HashSet<Asset>();
		var sidecars = new List<(string Name, string Path, bool FolderInfo)>();
		var localInputs = new Dictionary<string, bool>( StringComparer.Ordinal );
		var slice = System.Diagnostics.Stopwatch.StartNew();
		while ( directories.TryPop( out var directory ) )
		{
			foreach ( var entry in new DirectoryInfo( directory ).EnumerateFileSystemInfos() )
			{
				cancel.ThrowIfCancellationRequested();
				if ( slice.ElapsedMilliseconds > 12 )
				{
					await Task.Yield();
					slice.Restart();
				}

				if ( entry.Attributes.HasFlag( FileAttributes.ReparsePoint ) ) continue;
				if ( entry is DirectoryInfo )
				{
					if ( !IgnoreDirectory( entry.Name, kind ) ) directories.Push( entry.FullName );
					continue;
				}

				if ( IgnoreFile( entry.Name ) ) continue;
				var path = entry.FullName;
				var name = $"{rootFolder}/" + Path.GetRelativePath( rootDirectory, path ).Replace( '\\', '/' );
				var folderInfo = entry.Name.Equals( ".folderinfo", StringComparison.OrdinalIgnoreCase );
				if ( folderInfo || entry.Extension.Equals( ".meta", StringComparison.OrdinalIgnoreCase ) )
				{
					sidecars.Add( (name, path, folderInfo) );
					continue;
				}

				var compiled = false;
				if ( kind == AssetPackKind.AssetPack )
				{
					compiled = entry.Extension.Length > 2 && entry.Extension.EndsWith( "_c", StringComparison.OrdinalIgnoreCase );
					var asset = AssetSystem.FindByPath( path );
					if ( compiled && asset is null )
						asset = AssetSystem.FindByPath( Path.GetRelativePath( rootDirectory, path[..^2] ) );

					if ( asset is not null && reviewed.Add( asset ) )
						pack.ReviewInputs( asset, rootDirectory, folder, name, localInputs );

					if ( compiled )
					{
						var source = FindSource( path, asset );
						if ( source is not null )
						{
							if ( !IsLocalPath( folder, source ) ) pack.missing.Add( new( name, source ) );
							continue;
						}
					}
				}

				pack.Content.Add( name, path, compiledOnly: compiled, sourceLength: ((FileInfo)entry).Length );
			}
		}

		// A deleted source can leave its GUID sidecar behind. Match against the files that actually ship,
		// including compiled-only imports whose on-disk source and compiled extensions differ.
		var shipped = pack.Content.Files.Select( x => x.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var compiledExtensions = kind == AssetPackKind.AssetPack ? GetCompiledExtensions() : Enumerable.Empty<(string Source, string Compiled)>().ToLookup( x => x.Source, x => x.Compiled );

		// Do the small reads and JSON edits in one worker pass. Awaiting each sidecar in the editor
		// context can make a folder with hundreds of sidecars take hundreds of frames.
		await Task.Run( () =>
		{
			foreach ( var sidecar in sidecars )
			{
				cancel.ThrowIfCancellationRequested();
				if ( !IsLocalPath( folder, sidecar.Path ) )
					throw new IOException( $"'{sidecar.Name}' moved outside the pack. Refresh the files and try again." );

				var hasOwner = sidecar.FolderInfo || FindSidecarOwner( sidecar.Name, shipped, compiledExtensions ) is not null;
				pack.AddSidecar( sidecar.Name, sidecar.Path, sidecar.FolderInfo, hasOwner );
			}
		}, cancel );

		pack.Content.Add( kind.ManifestName(), null, JsonSerializer.SerializeToUtf8Bytes( new { Version = 1, Root = root } ) );
		return pack;
	}

	/// <summary>
	/// Snapshots the editor's registered source extensions before disk work moves to a worker thread.
	/// </summary>
	internal static ILookup<string, string> GetCompiledExtensions()
	{
		var extensions = from type in AssetType.All
						 from source in type.FileExtensions
						 select (Source: "." + source, Compiled: type.FileExtension + "_c");

		return extensions.ToLookup( x => x.Source, x => x.Compiled, StringComparer.OrdinalIgnoreCase );
	}

	/// <summary>
	/// Finds the shipped owner of a .meta file, preserving its on-disk spelling. An imported source can
	/// have several possible compiled types, so only attach its sidecar when exactly one owner matches.
	/// </summary>
	internal static string FindSidecarOwner( string path, HashSet<string> shipped, ILookup<string, string> compiledExtensions )
	{
		var source = path[..^5];
		if ( shipped.TryGetValue( source, out var owner ) || shipped.TryGetValue( source + "_c", out owner ) )
			return owner;

		string match = null;
		foreach ( var extension in compiledExtensions[Path.GetExtension( source )] )
		{
			if ( !shipped.TryGetValue( Path.ChangeExtension( source, extension ), out owner ) ) continue;
			if ( match is not null && match != owner ) return null;

			match = owner;
		}

		return match;
	}

	static string FindSource( string compiled, Asset asset )
	{
		var canonical = compiled[..^2];
		foreach ( var path in new[] { asset?.AbsoluteSourcePath, asset?.AbsolutePath, canonical } )
		{
			if ( File.Exists( path ) && !path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) )
				return path;
		}

		// During an asset scan the compiled path may not have been registered yet.
		// For example, the source of a .vsnd_c can be any of the sound type's input extensions.
		var type = AssetType.ResolveFromPath( canonical );
		return type?.FileExtensions.Select( ext => Path.ChangeExtension( canonical, ext ) ).FirstOrDefault( File.Exists );
	}

	void AddSidecar( string name, string path, bool folderInfo, bool hasOwner )
	{
		var bytes = File.ReadAllBytes( path );
		var json = ReadMetadata( bytes, name, required: hasOwner );

		if ( !hasOwner )
		{
			// Raw inputs from other tools can also be called .meta.
			if ( json is null || !json.Any( x => x.Key.ToLowerInvariant() is "guid" or "publish" or "workshopid" or "import" ) )
				Content.Add( name, null, bytes );
			return;
		}

		RemovePublishingMetadata( json, folderInfo );
		if ( !folderInfo || json.Count > 0 )
			Content.Add( name, null, JsonSerializer.SerializeToUtf8Bytes( json ) );
	}

	/// <summary>
	/// Reads editor metadata. An unowned .meta file may contain raw data from another tool.
	/// </summary>
	internal static JsonObject ReadMetadata( ReadOnlySpan<byte> bytes, string path, bool required = true )
	{
		var preamble = System.Text.Encoding.UTF8.Preamble;
		if ( bytes.StartsWith( preamble ) ) bytes = bytes[preamble.Length..];

		try
		{
			var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
			if ( JsonNode.Parse( bytes, documentOptions: options ) is JsonObject json ) return json;
		}
		catch ( JsonException ) when ( !required ) { }

		if ( required ) throw new InvalidDataException( $"Expected a JSON object in '{path}'." );
		return null;
	}

	/// <summary>
	/// Removes publishing links from distributed metadata. Returns true when the bytes need rewriting.
	/// </summary>
	internal static bool RemovePublishingMetadata( JsonObject json, bool folderInfo )
	{
		var count = json.Count;
		for ( var i = count - 1; i >= 0; i-- )
		{
			var key = json.GetAt( i ).Key;
			if ( key.Equals( "WorkshopId", StringComparison.OrdinalIgnoreCase ) || (!folderInfo && key.Equals( "publish", StringComparison.OrdinalIgnoreCase )) )
				json.RemoveAt( i );
		}

		return json.Count != count;
	}

	void ReviewInputs( Asset asset, string assets, string folder, string name, Dictionary<string, bool> localInputs )
	{
		var inputs = asset.GetInputDependencies().Concat( asset.GetAdditionalContentFiles() )
			.Concat( asset.GetUnrecognizedReferencePaths() )
			.Concat( asset.GetReferences( false ).OfType<Asset>().Select( x => x.AbsolutePath ) );
		foreach ( var input in inputs.Where( x => !string.IsNullOrWhiteSpace( x ) ) )
		{
			if ( !localInputs.TryGetValue( input, out var local ) )
			{
				var absolute = Path.IsPathFullyQualified( input ) ? input : AssetSystem.FindByPath( input )?.AbsolutePath
					?? FileSystem.Content?.GetFullPath( input ) ?? Path.Combine( assets, input );
				local = File.Exists( absolute ) && IsLocalPath( folder, absolute );
				localInputs.Add( input, local );
			}

			if ( !local )
				missing.Add( new( name, input ) );
		}
	}

}
