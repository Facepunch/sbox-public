using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using static Editor.ProjectPublisher;

namespace Editor;

public partial class StandaloneExporter
{
	static Logger Logger = new Logger( "Exporter" );

	public Project Project => _exportConfig.Project;
	public IReadOnlyList<QueuedFile> Files => _files.AsReadOnly();

	public PackageManifest PackageManifest { get; protected set; }
	public StandaloneManifest StandaloneManifest { get; protected set; }

	public Action<ExportProgress> OnProgressChanged { get; set; }

	private List<QueuedFile> _files = new();
	private readonly List<string> _temporarySources = new();
	private readonly Dictionary<string, int> _destinations = new( StringComparer.OrdinalIgnoreCase );
	private readonly Dictionary<string, string> _folders = new( StringComparer.OrdinalIgnoreCase );
	private ExportConfig _exportConfig;

	StandaloneExporter( ExportConfig config )
	{
		StandaloneManifest = new StandaloneManifest();
		PackageManifest = new PackageManifest { IncludeShippedContent = true };
		_exportConfig = config;
	}

	async Task GenerateAssetManifest( IProgress progress = null, CancellationToken cancel = default )
	{
		await PackageManifest.BuildFromAssets( _exportConfig.Project, progress, cancel );
	}

	public static async Task<StandaloneExporter> FromConfig( ExportConfig config )
	{
		var p = new StandaloneExporter( config );
		await p.GenerateAssetManifest();
		return p;
	}

	private void QueueCopyFile( string targetDir, ProjectFile file, BuildStep type )
	{
		var fileName = file.Name;
		var targetPath = Path.Combine( targetDir, fileName );

		if ( file.Contents is not null )
		{
			targetPath = WithOneFolderCasing( Path.GetFullPath( targetPath ) );
			Directory.CreateDirectory( Path.GetDirectoryName( targetPath ) );

			if ( File.Exists( targetPath ) ) File.Delete( targetPath );
			File.WriteAllBytes( targetPath, file.Contents );
		}
		else if ( file.AbsolutePath is not null )
		{
			var sourcePath = file.AbsolutePath;
			QueueCopy( sourcePath, targetPath, type );
		}
		else
		{
			Log.Warning( $"Unable to copy {file.Name} - has no content defined!" );
		}

		file.Skip = true;
	}

	public async Task Run()
	{
		Logger.Info( $"Exporting {Project.Config.Title} to {_exportConfig.TargetDir}" );

		ValidateExecutableName( _exportConfig.ExecutableName );
		ValidatePlatformFiles();

		Logger.Info( $"Compiling assemblies.." );
		await Compile();

		Logger.Info( $"Building manifest.." );
		await BuildManifest();

		Logger.Info( $"Writing executable.." );
		WriteExecutable();

		Logger.Info( $"Copying files.." );
		await CopyAllFiles();

		ValidateExportedRuntime();

		Logger.Info( $"Export complete!" );
	}

	private async Task BuildManifest()
	{
		// The compiled game assemblies, into assets/.bin
		if ( _exportConfig.AssemblyFiles is not null )
		{
			foreach ( var f in _exportConfig.AssemblyFiles )
			{
				if ( f.Value is byte[] bytes )
				{
					await AddFile( bytes, f.Key );
				}
			}
		}

		// Add assets from Cloud.Model( .. ) etc
		foreach ( var package in _exportConfig.CodePackages )
		{
			await AddCodePackageReference( package );
		}

		// Make sure we're copying into a directory that exists
		Directory.CreateDirectory( _exportConfig.TargetDir );

		// Create standalone properties - these go into the executable's resources, see WriteExecutable
		StandaloneManifest = CreateStandaloneManifest( _exportConfig.TargetDir );

		// Build queue
		QueueAddonFiles( _exportConfig.TargetDir, BuildStep.CopyProjectAssets );
		QueueBaseFiles( _exportConfig.TargetDir );
	}

	private async Task CopyAllFiles()
	{
		var orderedFiles = _files.OrderBy( x => x.Step );
		try
		{
			foreach ( var f in orderedFiles )
			{
				await CopyFileAsync( f );
			}
		}
		finally
		{
			foreach ( var source in _temporarySources )
			{
				try { File.Delete( source ); }
				catch ( Exception exception ) { Logger.Warning( exception, $"Couldn't remove temporary export file {source}" ); }
			}
			_temporarySources.Clear();
		}
	}


	private StandaloneManifest CreateStandaloneManifest( string baseDir )
	{
		if ( !_exportConfig.Project.Config.TryGetMeta( "ControlModes", out ControlModeSettings controlSettings ) )
			controlSettings = new();

		return new StandaloneManifest()
		{
			BuildDate = _exportConfig.BuildDate,
			ExecutableName = _exportConfig.ExecutableName,
			Ident = _exportConfig.Project.Package.Ident,
			Name = _exportConfig.Project.Package.Title,
			AppId = _exportConfig.AppId,

			IsVRProject = controlSettings.IsVROnly
		};
	}

	private void QueueAddonFiles( string baseDir, BuildStep type )
	{
		var targetDir = Path.Combine( baseDir, Standalone.GamePath );
		Directory.CreateDirectory( targetDir );

		var targets = PackageManifest.Assets.Where( x => !x.Skip ).ToArray();
		var tasks = new List<Task>();

		foreach ( var t in targets )
		{
			QueueCopyFile( targetDir, t, type );
		}
	}

	private void QueueBaseFiles( string baseDir )
	{
		var engineDir = Environment.CurrentDirectory;

		void QueueFrom( IEnumerable<string> paths )
		{
			foreach ( var file in paths )
			{
				var relativePath = Path.GetRelativePath( engineDir, file );
				var targetPath = Path.Combine( baseDir, relativePath );

				QueueCopy( file, targetPath, BuildStep.CopyCoreAssets );
			}
		}

		{
			// The engine's own content. The game's assets, and anything they reference, are already in the manifest.
			var coreFiles = GetCoreFiles( engineDir );
			QueueFrom( coreFiles );

			// Copy surface references beside the game's assets so shared files are only copied once.
			foreach ( var reference in GetCoreSurfaceReferences( engineDir, coreFiles ) )
			{
				QueueCopy( reference.AbsolutePath, Path.Combine( baseDir, Standalone.GamePath, reference.RelativePath ), BuildStep.CopyCoreAssets );
			}

			// Fetch all the DLLs we need to run the engine
			QueueFrom( GetDllFiles( engineDir ) );

			// And the .NET runtime they run on, which the executable looks for in bin/dotnet before an installed one: the
			// engine's own build, with its licence and notices
			var runtime = RuntimeDirectory( engineDir );
			foreach ( var file in GetRuntimeFiles( runtime ) )
			{
				QueueCopy( file, Path.Combine( baseDir, "bin", "dotnet", Path.GetRelativePath( runtime, file ) ), BuildStep.CopyRuntime );
			}
		}

		//
		// Fetch code resources (resource manifest stuff from native)
		//
		{
			var codeResources = GetCodeResources( engineDir );

			foreach ( var resource in codeResources )
			{
				var sourcePath = resource.AbsolutePath;
				var targetPath = Path.Combine( baseDir, $"core/{resource.RelativePath}" );

				// Only copy compiled resources
				if ( !sourcePath.EndsWith( "_c" ) )
					sourcePath += "_c";

				if ( !targetPath.EndsWith( "_c" ) )
					targetPath += "_c";

				QueueCopy( sourcePath, targetPath, BuildStep.CopyCode );
			}
		}

		//
		// Copy loose files
		//
		{
			// Have to copy this or the engine will crash super early. Not sure we actually use it though
			QueueCopy( $"{engineDir}/bin/assettypes.txt", $"{baseDir}/bin/assettypes.txt", BuildStep.CopyMisc );
		}

		//
		// Splash screen image, which the splash reads as a PNG before the resource system starts. Without one, the
		// game starts on black: an exported game's loading screens don't show the platform's logo.
		//
		if ( !string.IsNullOrEmpty( _exportConfig.StartupImage ) )
		{
			using var image = LoadStartupImage( _exportConfig.StartupImage );
			QueueStartupImagePng( image, $"{baseDir}/core/materials/startup_background_color.png" );
		}
	}

	static readonly string[] StartupImageExtensions = [".png", ".jpg", ".jpeg"];

	/// <summary>
	/// The startup image as a bitmap, from an image file or a texture asset. Paths are absolute, as the image picker
	/// stores them, or relative to the project's assets.
	/// </summary>
	private Bitmap LoadStartupImage( string path )
	{
		if ( StartupImageExtensions.Contains( Path.GetExtension( path ), StringComparer.OrdinalIgnoreCase ) )
		{
			var file = Path.IsPathRooted( path ) ? path : Path.Combine( Project.GetAssetsPath(), path );
			var bitmap = File.Exists( file ) ? Bitmap.CreateFromBytes( File.ReadAllBytes( file ) ) : null;
			if ( !bitmap.IsValid() )
				throw new InvalidOperationException( $"Couldn't read selected startup image '{path}'" );

			return bitmap;
		}

		// The resource system only loads asset-relative paths
		if ( Path.IsPathRooted( path ) && AssetSystem.FindByPath( path ) is { } asset )
			path = asset.Path;

		var texture = Texture.Load( path, false );
		if ( !texture.IsValid() || texture.IsError )
			throw new InvalidOperationException( $"Couldn't load selected startup image '{path}'" );

		using var textureBitmap = texture.GetBitmap();
		if ( !textureBitmap.IsValid() )
			throw new InvalidOperationException( $"Couldn't read selected startup image '{path}'" );

		var desc = texture.Desc;
		var width = desc.m_nDisplayRectWidth > 0 ? Math.Min( desc.m_nDisplayRectWidth, textureBitmap.Width ) : textureBitmap.Width;
		var height = desc.m_nDisplayRectHeight > 0 ? Math.Min( desc.m_nDisplayRectHeight, textureBitmap.Height ) : textureBitmap.Height;
		return textureBitmap.Crop( new Rect( 0, 0, width, height ) );
	}

	private void QueueStartupImagePng( Bitmap image, string destination )
	{
		var source = Path.Combine( Path.GetTempPath(), $"sbox-startup-{Guid.NewGuid():N}.png" );
		try
		{
			File.WriteAllBytes( source, image.ToPng() );
			_temporarySources.Add( source );
			QueueCopy( source, destination, BuildStep.CopyMisc );
		}
		catch
		{
			File.Delete( source );
			throw;
		}
	}

	/// <summary>
	/// Copy a file into the export, once. The last queued for a destination wins, like a chosen startup image over the default.
	/// </summary>
	private void QueueCopy( string source, string dest, BuildStep type )
	{
		var destination = WithOneFolderCasing( Path.GetFullPath( dest ) );
		var file = new QueuedFile( source, destination, type );

		if ( _destinations.TryGetValue( destination, out var index ) )
		{
			_files[index] = file;
			return;
		}

		_destinations[destination] = _files.Count;
		_files.Add( file );
	}

	/// <summary>
	/// <paramref name="path"/> with each folder in the export spelled as the first file to use it did. Paths that differ
	/// only by case are one folder to the game, and to Windows, but several on a file system that tells them apart, where
	/// the game would only find the files in one of them.
	/// </summary>
	private string WithOneFolderCasing( string path )
	{
		var root = Path.GetFullPath( _exportConfig.TargetDir );
		var parts = Path.GetRelativePath( root, path ).Split( Path.DirectorySeparatorChar );

		var folder = root;
		for ( int i = 0; i < parts.Length - 1; i++ )
		{
			var next = Path.Combine( folder, parts[i] );
			if ( !_folders.TryGetValue( next, out var spelled ) )
				_folders[next] = spelled = next;

			folder = spelled;
		}

		return Path.Combine( folder, parts[^1] );
	}

	private async Task CopyFileAsync( QueuedFile file )
	{
		//
		// Make sure we have a directory to copy into
		//
		{
			var targetDir = Path.GetDirectoryName( file.Destination );
			if ( !Directory.Exists( targetDir ) ) Directory.CreateDirectory( targetDir );
		}

		//
		// Attempt to copy the file
		//
		try
		{
			// Check if the file exists first - there's no point in spinning up a task if it doesn't.
			if ( !File.Exists( file.Source ) )
			{
				file.State = QueuedFileState.FileNotFound;
				return;
			}

			await Task.Run( () =>
			{
				try
				{
					File.Copy( file.Source, file.Destination, true );
					file.State = QueuedFileState.Copied;
				}
				catch ( Exception ex )
				{
					Log.Error( ex );
					file.State = QueuedFileState.FailedToCopy;
				}
			} );
		}
		finally
		{
			TriggerProgessChanged( file );
		}
	}

	/// <summary>
	/// Manually add a file to the manifest
	/// </summary>
	public Task AddFile( byte[] contents, string relativePath )
	{
		return PackageManifest.AddFile( contents, relativePath );
	}

	/// <summary>
	/// Manually add a file to the manifest
	/// </summary>
	public Task AddFile( string contents, string relativePath )
	{
		return PackageManifest.AddTextFile( contents, relativePath );
	}

	/// <summary>
	/// If the code is referencing a package - we can add it to the manifest using this.
	/// </summary>
	public Task AddCodePackageReference( string package )
	{
		return PackageManifest.AddCodePackageReference( package );
	}

	private void TriggerProgessChanged( QueuedFile file )
	{
		if ( OnProgressChanged is not null )
		{
			var extension = Path.GetExtension( file.Source );
			var assetType = AssetType.FromExtension( extension );

			var filesTotal = Files.Count;
			var filesDone = Files.Count( x => x.State != QueuedFileState.Waiting );
			var filesLeft = Files.Count( x => x.State == QueuedFileState.Waiting );

			var progressFraction = (float)(filesTotal - filesLeft) / filesTotal;
			var actionText = $"Copying files ({(progressFraction * 100f).CeilToInt()}%)";
			var stepString = file.Step.GetDescription();

			var buildIssues = new string[Files.Count( x => x.State != QueuedFileState.Waiting && x.State != QueuedFileState.Copied )];
			var issueIdx = 0;

			for ( int fileIdx = 0; fileIdx < Files.Count; fileIdx++ )
			{
				var processedFile = Files[fileIdx];

				if ( processedFile.State == QueuedFileState.Waiting )
					continue;

				if ( processedFile.State == QueuedFileState.Copied )
					continue;

				if ( processedFile.State == QueuedFileState.FailedToCopy )
					buildIssues[issueIdx] = $"Failed to copy '{processedFile.Source}' during step '{processedFile.Step.GetDescription()}'";

				if ( processedFile.State == QueuedFileState.FileNotFound )
					buildIssues[issueIdx] = $"File '{processedFile.Source}' not found during step '{processedFile.Step.GetDescription()}'";

				issueIdx++;
			}

			var progress = new ExportProgress()
			{
				ProgressFraction = progressFraction,
				CurrentOperation = stepString,
				FilesDone = filesDone,
				FilesTotal = filesTotal,
				BuildIssues = buildIssues
			};

			UpdateProgress( progress );
		}
	}
}
