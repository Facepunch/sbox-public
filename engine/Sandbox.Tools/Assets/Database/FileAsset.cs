using Sandbox.AssetCompiler;
using System;

namespace Editor;

/// <summary>
/// What was last found out about an asset's compiled file, when this many files had changed.
/// </summary>
internal sealed record AssetBuildState( CompileState State, string Reason, int ContentChanges );

/// <summary>
/// An asset made of files in the mounted folders (<see cref="AssetDatabase"/>).
/// </summary>
[SkipHotload]
internal sealed class FileAsset : Asset
{
	readonly List<AssetFile> files = [];

	internal FileAsset( uint id, AssetType type )
	{
		AssetId = id;
		AssetType = type;
	}

	/// <summary>
	/// The file it's made from, or null if there's only a compiled one.
	/// </summary>
	internal AssetFile SourceFile { get; private set; }

	/// <summary>
	/// Its compiled file, or null if there's none.
	/// </summary>
	internal AssetFile CompiledFile { get; private set; }

	/// <summary>
	/// The folder its files are in, the one that hides the others.
	/// </summary>
	internal AssetFolder TopFolder => files.MinBy( x => x.Folder.Order )?.Folder;

	/// <summary>
	/// What compiled files that use it call it.
	/// </summary>
	internal string ResourceName { get; private set; } = "";

	internal AssetBuildState LastBuild { get; set; }

	/// <summary>
	/// What it's compiled from in memory instead of its source, or null.
	/// </summary>
	internal string PreviewSource { get; set; }
	internal bool PreviewFailed { get; set; }

	/// <summary>
	/// The names of the resources that load from memory for its preview.
	/// </summary>
	internal IReadOnlyList<string> PreviewedResources { get; set; } = [];
	internal bool IsPreviewed => PreviewSource is not null;

	/// <summary>
	/// Whether it has a file and it's still as it was.
	/// </summary>
	internal bool HasFile( AssetFolder folder, string path, FileStamp stamp ) => files.Exists( x => IsFile( x, folder, path ) && x.Stamp == stamp );

	static bool IsFile( AssetFile file, AssetFolder folder, string path ) => file.Folder == folder && string.Equals( file.RelativePath, path, StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Adds a file, or replaces what's known of it. False if that's the same.
	/// </summary>
	internal bool SetFile( AssetFile file )
	{
		var known = files.FindIndex( x => IsFile( x, file.Folder, file.RelativePath ) );
		if ( known >= 0 && files[known] == file ) return false;

		if ( known >= 0 ) files[known] = file;
		else files.Add( file );
		FilesChanged();
		return true;
	}

	internal bool RemoveFiles( Predicate<AssetFile> match )
	{
		if ( files.RemoveAll( match ) == 0 ) return false;
		FilesChanged();
		return true;
	}

	void FilesChanged()
	{
		AssetFile First( bool compiled ) => files.Where( x => x.IsCompiled == compiled ).OrderBy( x => x.Folder.Order ).ThenBy( x => x.ExtensionOrder ).FirstOrDefault();

		SourceFile = First( compiled: false );
		CompiledFile = First( compiled: true );
		if ( (SourceFile ?? CompiledFile) is { } file )
			ResourceName = System.IO.Path.ChangeExtension( file.RelativePath, AssetType.FileExtension ).NormalizeFilename( false );
	}

	// The file system's own case, as other systems than Windows tell them apart
	static string OnDisk( AssetFile file ) => file?.FullPath ?? "";

	internal override void UpdateInternals()
	{
		var file = SourceFile ?? CompiledFile;

		Name = System.IO.Path.GetFileNameWithoutExtension( file?.RelativePath ?? RelativePath ?? "" ).NormalizeFilename( false );
		RelativePath = (file?.RelativePath ?? RelativePath ?? "").NormalizeFilename( false );
		Path = ResourceName;
		AbsolutePath = OnDisk( file );
		AbsoluteSourcePath = OnDisk( SourceFile );
		AbsoluteCompiledPath = OnDisk( CompiledFile );
		IsDeleted = file is null;
		if ( IsDeleted ) return;

		Guid = ResolveGuid( RelativePath, MetaData );

		if ( AssetSystem.CloudDirectory is not null )
			Package = AssetSystem.CloudDirectory.FindPackage( AbsolutePath, RelativePath );

		IsTrivialChild = AssetDatabase.InfoOf( this )?.Info?.IsGenerated == true;

		// Reload all tags.
		LoadUserTags();
		UpdateAutoTags();
	}

	internal static Guid ResolveGuid( string path, MetaData meta )
	{
		// Cloud and compiled-only assets have nowhere to persist a new GUID.
		if ( meta is null )
			return NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out var existing ) ? existing : Guid.Empty;

		if ( !NativeEngine.g_pResourceSystem.GetOrCreateGuid( path, out var guid ) )
			return Guid.Empty;

		if ( NativeEngine.g_pResourceSystem.NeedsGuidWrite( path ) )
			meta.Set( "guid", guid );

		return guid;
	}

	public override bool CanRecompile => SourceFile is not null && AssetType.IsCompiled;

	internal override bool EnsureCurrentForLoad() => AssetDatabase.EnsureCurrentForLoad( this );

	public override string GetCompiledFile( bool absolute = false ) => absolute ? OnDisk( CompiledFile ) : CompiledFile?.RelativePath.NormalizeFilename( false ) ?? "";

	public override string GetSourceFile( bool absolute = false ) => absolute ? OnDisk( SourceFile ) : SourceFile?.RelativePath.NormalizeFilename( false ) ?? "";

	internal override int FindIntEditInfo( string name ) =>
		AssetDatabase.InfoOf( this )?.Info?.Ints.Find( x => string.Equals( x.Name, name, StringComparison.OrdinalIgnoreCase ) ).Value ?? 0;

	public override string FindStringEditInfo( string name ) =>
		AssetDatabase.InfoOf( this )?.Info?.Strings.Find( x => string.Equals( x.Name, name, StringComparison.OrdinalIgnoreCase ) ).Value ?? "";

	/// <summary>
	/// Try to open this asset in a supported editor, or else in the program the system opens its file with.
	/// </summary>
	public override void OpenInEditor()
	{
		if ( AssetType == AssetType.Material )
		{
			EditorUtility.InspectorObject = this;
			return;
		}

		if ( AssetType == AssetType.Shader )
		{
			EditorEvent.Run( "open.shader", AbsolutePath );
			return;
		}

		if ( AssetType == AssetType.MapFile )
		{
			EditorEvent.Run( "open.map", this );
			return;
		}

		if ( IAssetEditor.OpenInEditor( this, out _ ) )
		{
			return;
		}

		var path = GetSourceFile( true );
		if ( string.IsNullOrEmpty( path ) ) path = AbsolutePath;

		RecordOpened();
		EditorUtility.OpenFile( path );
	}

	public override List<Asset> GetReferences( bool deep ) => AssetDatabase.References( this, deep );

	public override List<Asset> GetCompileInputs() => AssetDatabase.CompileInputs( this );

	public override List<Asset> GetDependants( bool deep ) => AssetDatabase.Users( this, deep );

	public override List<Asset> GetParents( bool deep ) => AssetDatabase.Parents( this, deep );

	public override List<string> GetAdditionalContentFiles() => [.. (AssetDatabase.InfoOf( this )?.Info?.RelatedFiles( ofGame: false ) ?? []).Select( FullPathOf )];

	public override List<string> GetAdditionalGameFiles() => [.. AssetDatabase.InfoOf( this )?.Info?.RelatedFiles( ofGame: true ) ?? []];

	public override List<string> GetInputDependencies() => [.. AssetDatabase.InputFiles( this ).Select( FullPathOf ).Distinct( StringComparer.OrdinalIgnoreCase )];

	static string FullPathOf( string path ) => AssetCompilers.Mounts.Locate( path, null ).FullPath;

	public override List<string> GetUnrecognizedReferencePaths() => [.. AssetDatabase.ReferenceNames( this ).Where( x => AssetDatabase.Find( x ) is null )];

	/// <summary>
	/// Whether its source is what its compiled file was made from. That says nothing about what else it was made from.
	/// </summary>
	internal bool IsSourceUnchangedSinceCompile()
	{
		if ( SourceFile is not { } source || AssetDatabase.InfoOf( this )?.Info is not { } info ) return false;

		var input = info.Inputs.Find( x => string.Equals( x.Path, source.RelativePath, StringComparison.OrdinalIgnoreCase ) );
		if ( input is null ) return false;

		try
		{
			return CompileSession.Checksum( System.IO.File.ReadAllBytes( source.FullPath ) ) == input.Checksum;
		}
		catch ( System.IO.IOException )
		{
			return false;
		}
	}

	public override bool Compile( bool full )
	{
		ThreadSafe.AssertIsMainThread();

		if ( AssetType == AssetType.Shader )
		{
			EditorEvent.Run( "compile.shader", Path );
			return true;
		}

		return CanRecompile && AssetDatabase.Compile( this, full );
	}

	/// <summary>
	/// Try to create a preview model if we're fbx, obj, etc
	/// </summary>
	public override Model GetPreviewModel()
	{
		return EditorUtility.CreateSourcePreview( GetSourceFile( true ) );
	}

	public override void RecordOpened() => LastOpened = DateTime.Now;

	public override bool IsCompiled => AssetType.HasDependencies && HasCompiledFile;

	public override bool IsCompiledAndUpToDate => AssetDatabase.StateOf( this ).State == CompileState.Compiled;

	public override bool IsCompileFailed => AssetDatabase.StateOf( this ).State == CompileState.Failed;

	public override ValueTask<bool> CompileIfNeededAsync( float timeout = 30.0f )
	{
		if ( IsCompiled || !CanRecompile )
			return new( false );

		Log.Warning( $"Not Compiled: {this} ({AssetDatabase.StateOf( this ).Reason})" );

		if ( Compile( true ) && IsCompiled )
			return new( true );

		Log.Warning( $"Error compiling {this}" );
		return new( false );
	}

	public override bool HasSourceFile => SourceFile is not null;

	public override bool HasCompiledFile => CompiledFile is not null;

	public override bool SetInMemoryReplacement( string sourceData ) => AssetDatabase.Preview( this, sourceData );

	public override void ClearInMemoryReplacement() => AssetDatabase.EndPreview( this );

	internal override void Uncache() => AssetDatabase.StopKeepingLoaded( this );

	internal override async Task<bool> CacheAsync()
	{
		if ( AssetType.IsGameResource || !HasCompiledFile || AssetDatabase.KeepLoaded( this ) )
			return true;

		await Task.Delay( 16 );
		return AssetDatabase.KeepLoaded( this );
	}
}
