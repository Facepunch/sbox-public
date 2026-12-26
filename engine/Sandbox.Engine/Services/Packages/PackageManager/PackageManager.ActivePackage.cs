using Sandbox.Menu;
using System.IO;
using Sandbox.Utility;
using System.Net;
using System.Threading;

namespace Sandbox;

internal static partial class PackageManager
{
	internal static NetworkAssetMount GameAssets => Application.GamePackage is { InstallsFromWorkshop: true } game
		? Find( game.FullIdent, exactName: true )?.NetworkAssets : null;

	/// <summary>
	/// Describes a package that is currently mounted. Mounted packages are shared between client, server and editor.
	/// We keep track of which host is using which package using Tags.
	/// </summary>
	public class ActivePackage : ICompileReferenceProvider
	{
		public Package Package { get; private set; }
		public BaseFileSystem FileSystem { get; private set; }

		/// <summary>
		/// Downloaded files owned by this package, including a shared Workshop mount when appropriate.
		/// </summary>
		BaseFileSystem ContentFileSystem { get; set; }

		internal NetworkAssetMount NetworkAssets => (ContentFileSystem as WorkshopFileSystem)?.Assets;

		public BaseFileSystem AssemblyFileSystem { get; private set; }

		/// <summary>
		/// The project settings folder
		/// </summary>
		public BaseFileSystem ProjectSettings { get; private set; } = new AggregateFileSystem();

		/// <summary>
		/// The project's localization folder
		/// </summary>
		public BaseFileSystem Localization { get; private set; } = new AggregateFileSystem();

		public HashSet<string> Tags { get; } = new( StringComparer.OrdinalIgnoreCase );

		internal static async Task<ActivePackage> Create( Package package, CancellationToken token, PackageLoadOptions options )
		{
			var o = new ActivePackage();
			o.Package = package;

			if ( package is LocalPackage localPackage )
			{
				if ( localPackage.TypeName == "map" )
					NativeEngine.FullFileSystem.AddProjectPath( localPackage.Project.Config.FullIdent, localPackage.ContentPath );

				// A local package mounts it's project's filesystems (don't use them directly!)
				o.FileSystem = new AggregateFileSystem();
				if ( !Application.IsEditor && !Application.IsStandalone )
				{
					o.FileSystem.Mount( localPackage.Project.CloudFileSystem );
					o.FileSystem.Mount( localPackage.Project.TransientFileSystem );
				}
				o.FileSystem.Mount( localPackage.Project.CodeFileSystem );
				o.FileSystem.Mount( localPackage.Project.AssetsFileSystem );

				o.ProjectSettings.Mount( localPackage.Project.ProjectSettingsFileSystem );

				o.Localization.Mount( localPackage.Project.LocalizationFileSystem );

				o.AssemblyFileSystem = new AggregateFileSystem();

				if ( Application.IsStandalone )
				{
					var binPath = Path.Combine( localPackage.Project.GetRootPath(), ".bin" );
					System.IO.Directory.CreateDirectory( binPath );
					o.AssemblyFileSystem.CreateAndMount( binPath );
				}
				else
				{
					o.AssemblyFileSystem.Mount( localPackage.AssemblyFileSystem );
				}

			}
			else
			{
				try
				{
					await o.DownloadAsync( token, options );
					token.ThrowIfCancellationRequested();
				}
				catch
				{
					o.DisposeFileSystems();
					throw;
				}
			}

			return o;
		}

		private async Task PrepareAssemblies( PackageLoadOptions options )
		{
			if ( HasPrecompiledDlls() ) return;

			if ( HasCodeArchives() )
			{
				options.Loading?.LoadingProgress( LoadingProgress.Create( $"Compiling {Package.Title}" ) );
				Api.Activity.LoadStage( "compile" );
				if ( !await CompileCodeArchive() )
					throw new InvalidOperationException( $"There were errors when compiling {Package.FullIdent}!" );
			}
			else if ( Package.TypeName == "game" )
			{
				throw new InvalidOperationException( $"'{Package.FullIdent}' has no precompiled assemblies or code archives." );
			}
		}

		/// <summary>
		/// Replace any superseded source before notifying its existing callers of the new mount.
		/// </summary>
		internal void Activate( PackageLoadOptions options )
		{
			var replaced = ActivePackages.Where( x => string.Equals( x.Package.FullIdent, Package.FullIdent, StringComparison.OrdinalIgnoreCase ) ).ToArray();

			// Code is compiled against the first package with an assembly's name and bound to the last one loaded, so a name has one owner
			if ( Package is not LocalPackage && FindAssemblyNameOwner( replaced ) is { } owner )
			{
				DisposeFileSystems();
				throw new InvalidDataException( $"'{Package.FullIdent}' has an assembly with the same name as one in '{owner.Package.FullIdent}'" );
			}

			foreach ( var previous in replaced )
			{
				Tags.UnionWith( previous.Tags );
				ActivePackages.Remove( previous );
				previous.Delete( reloadResources: false );
			}

			ActivePackages.Add( this );
			Mount( options.ReloadResources );

			Tags.Add( options.ContextTag );
			foreach ( var tag in Tags.ToArray() )
				OnPackageInstalledToContext?.Invoke( this, tag );
		}

		ActivePackage FindAssemblyNameOwner( ActivePackage[] replaced )
		{
			var names = AssemblyNames( AssemblyFileSystem ).ToHashSet( StringComparer.OrdinalIgnoreCase );
			if ( names.Count == 0 )
				return null;

			return ActivePackages.Except( replaced ).FirstOrDefault( x => AssemblyNames( x.AssemblyFileSystem ).Any( names.Contains ) );
		}

		// Projects keep their assemblies under /.bin, so look anywhere like Lookup does
		static IEnumerable<string> AssemblyNames( BaseFileSystem assemblies ) =>
			assemblies?.FindFile( "/", "*.dll", true ).Select( x => System.IO.Path.GetFileName( x ) ) ?? [];

		public void AddContextTag( string tag )
		{
			Tags.Add( tag );

			// this tag just became active
			OnPackageInstalledToContext?.Invoke( this, tag );
		}

		public void RemoveContextTag( string tag )
		{
			Tags.Remove( tag );
		}

		BaseFileSystem localizationFolder, settingsFolder;

		// A host revision can add the first file in either folder after installation.
		internal void MountDataFolders()
		{
			if ( localizationFolder is null && FileSystem.DirectoryExists( "localization" ) )
				localizationFolder = Localization.CreateAndMount( FileSystem, "localization" );
			if ( settingsFolder is null && FileSystem.DirectoryExists( "ProjectSettings" ) )
				settingsFolder = ProjectSettings.CreateAndMount( FileSystem, "ProjectSettings" );
		}

		/// <summary>
		/// Set the filesystem up from this downloaded asset
		/// </summary>
		private async Task DownloadAsync( CancellationToken token, PackageLoadOptions options )
		{
			Assert.True( Package.IsRemote );

			ContentFileSystem = await Package.Download( token, options );

			if ( ContentFileSystem is null )
			{
				throw new WebException( $"Unable to download package '{Package.FullIdent}'" );
			}

			// Its shaders an older engine compiled start compiling now, behind the loading screen; the mount doesn't wait
			// (a Workshop-backed package's started as its item mounted)
			if ( ContentFileSystem is PackageFileSystem downloaded ) PackageShaderWarmup.Start( downloaded.Redirect, Package.Title );

			//
			// Mount downloaded filesystem as our main filesystem
			//
			FileSystem = new AggregateFileSystem();
			FileSystem.Mount( ContentFileSystem );

			MountDataFolders();

			AssemblyFileSystem = new AggregateFileSystem();
			if ( Package.TypeName is not ("game" or "tool") )
				return;

			//
			// Only the package's code archives. Its files can come from a workshop item anyone can upload to, and
			// nothing checks a dll before it loads, so dlls only ever come from the backend or our own compile.
			//
			if ( FileSystem.DirectoryExists( ".bin" ) )
			{
				var archives = new MemoryFileSystem();
				foreach ( var file in FileSystem.FindFile( ".bin", "*.cll", true ) )
				{
					var directory = System.IO.Path.GetDirectoryName( file );
					if ( !string.IsNullOrEmpty( directory ) ) archives.CreateDirectory( directory );
					archives.WriteAllBytes( file, FileSystem.ReadAllBytes( $".bin/{file}" ).ToArray() );
				}

				AssemblyFileSystem.Mount( archives );
			}

			MemoryFileSystem dllFs = null;

			if ( CompilesOnBackend() )
			{
				// Prefer the backend's exact build, including a complete cached copy while the backend is busy.
				// Without any there's nothing else to run, so wait out the compile.
				var hasArchives = HasCodeArchives();
				(dllFs, var error) = await DownloadCompiledDllAsync( waitForCompile: !hasArchives, token );

				if ( dllFs is null && !hasArchives )
					throw new System.Exception( $"Couldn't get the code for '{Package.FullIdent}': {error}" );
			}
			else if ( !HasCodeArchives() && HasManifestDlls() )
			{
				Log.Warning( $"'{Package.FullIdent}' only has prebuilt dlls, which never load - it has no code until it's republished" );
			}

			if ( dllFs != null )
			{
				AssemblyFileSystem.Mount( dllFs );
			}

			if ( !options.SkipCode ) await PrepareAssemblies( options );
		}

		/// <summary>
		/// Only games compile on the backend. Tools compile their code archives locally.
		/// </summary>
		private bool CompilesOnBackend()
		{
			if ( Backend.Package is null || Package.Revision is not { VersionId: > 0 } )
				return false;

			if ( Package.TypeName != "game" )
				return false;

			return HasManifestDlls() || HasCodeArchives();
		}

		/// <summary>
		/// How long one request to the backend for the compile can take. It answers Pending itself after ~20s.
		/// </summary>
		static readonly TimeSpan CompiledDllTimeout = TimeSpan.FromSeconds( 60 );

		/// <summary>
		/// How long to wait before asking again while it compiles, when the backend doesn't say.
		/// </summary>
		static readonly TimeSpan CompiledDllRetry = TimeSpan.FromSeconds( 10 );

		/// <summary>
		/// The package's dll compiled by the backend against our engine version, queueing the compile if nobody has
		/// asked for it yet. With <paramref name="waitForCompile"/> it keeps asking until the compile is done.
		/// Otherwise a pending build can use a previous download of this exact revision and engine version.
		/// </summary>
		private async Task<(MemoryFileSystem Dlls, string Error)> DownloadCompiledDllAsync( bool waitForCompile, CancellationToken token )
		{
			var ident = Package.FullIdent;
			var revision = Package.Revision.VersionId;
			var engineVersion = Sandbox.Engine.Protocol.Api;

			// A revision's dlls for a version never change, so the last answer is good for installing offline
			var cacheKey = $"dlls.{ident}.{revision}.{engineVersion}";

			ManifestSchema.File[] files;
			var cacheOnly = false;

			try
			{
				LoadingScreen.Subtitle = "Fetching compiled code";

				while ( true )
				{
					using var timeout = CancellationTokenSource.CreateLinkedTokenSource( token );
					timeout.CancelAfter( CompiledDllTimeout );

					var response = await Backend.Package.GetDll( ident, revision, engineVersion, timeout.Token );

					if ( response.Content is { Status: "Compiled", Dlls.Length: > 0 } result )
					{
						files = result.Dlls.Select( x => new ManifestSchema.File { Url = x.Url, Crc = x.Crc, Size = x.Size, Path = x.Path } ).ToArray();
						Services.ServiceCache.WriteDisk( cacheKey, files );
						break;
					}

					var pending = response.Content?.Status == "Pending";
					if ( pending && !waitForCompile && Services.ServiceCache.TryReadDisk( cacheKey, out files ) && files.Length > 0 )
					{
						// Don't wait for a download from an old URL. A missing or damaged file falls back to the archives.
						cacheOnly = true;
						break;
					}

					var reason = pending ? "it's still compiling" : $"{(int)response.StatusCode} {response.Content?.Error ?? response.Error?.Content}";

					if ( !pending || !waitForCompile )
					{
						Log.Info( $"No compiled dll for {ident} on engine version {engineVersion} ({reason})" );
						return (null, reason);
					}

					LoadingScreen.Subtitle = "Waiting for the server to compile it";
					await Task.Delay( response.Headers.RetryAfter?.Delta ?? CompiledDllRetry, token );
				}
			}
			catch ( Exception e ) when ( !token.IsCancellationRequested )
			{
				if ( !Services.ServiceCache.TryReadDisk( cacheKey, out files ) )
				{
					Log.Warning( e, $"Couldn't fetch the compiled dll for {ident} ({e.Message})" );
					return (null, e.Message);
				}
			}
			finally
			{
				LoadingScreen.Subtitle = null;
			}

			return await LoadCompiledDllsAsync( ident, files, cacheOnly, token );
		}

		internal static async Task<(MemoryFileSystem Dlls, string Error)> LoadCompiledDllsAsync( string ident, ManifestSchema.File[] files, bool cacheOnly, CancellationToken token )
		{
			var memFs = new MemoryFileSystem();

			foreach ( var file in files )
			{
				byte[] bytes;

				try
				{
					LoadingScreen.Subtitle = System.IO.Path.GetFileName( file.Path );
					bytes = await GetCachedDllAsync( file, cacheOnly, token );
				}
				catch ( Exception e ) when ( !token.IsCancellationRequested )
				{
					Log.Warning( e, $"Couldn't download the compiled {file.Path} for {ident} ({e.Message})" );
					return (null, $"couldn't download {file.Path}");
				}
				finally
				{
					LoadingScreen.Subtitle = null;
				}

				// All or nothing - compiling the code archives brings its own copy of every assembly
				if ( bytes is null || Crc64.FromBytes( bytes ) != Convert.ToUInt64( file.Crc, 16 ) )
				{
					Log.Warning( $"Compiled {file.Path} for {ident} didn't download intact" );
					return (null, $"{file.Path} didn't download intact");
				}

				memFs.WriteAllBytes( System.IO.Path.GetFileName( file.Path ), bytes );
			}

			return (memFs, null);
		}

		/// <summary>
		/// The dll's bytes from the download cache, fetched into it first when they aren't there or
		/// don't match the backend's crc. Nothing checks them before they load, so they must come from the backend.
		/// </summary>
		private static async Task<byte[]> GetCachedDllAsync( ManifestSchema.File file, bool cacheOnly, CancellationToken token )
		{
			var crc = Convert.ToUInt64( file.Crc, 16 );
			var cachePath = AssetDownloadCache.GetAbsolutePath( file.Path, crc );

			if ( System.IO.File.Exists( cachePath ) )
			{
				var cached = await System.IO.File.ReadAllBytesAsync( cachePath, token );
				if ( Crc64.FromBytes( cached ) == crc )
					return cached;
			}

			if ( cacheOnly ) return null;

			var bytes = await Sandbox.Utility.Web.GrabFile( file.Url, token );
			if ( bytes is not null && Crc64.FromBytes( bytes ) == crc )
			{
				AssetDownloadCache.StoreFile( file.Path, crc, bytes );
			}

			return bytes;
		}

		internal bool HasPrecompiledDlls()
		{
			return AssemblyFileSystem?.FindFile( "/", "*.dll", true ).Any() ?? false;
		}

		internal bool HasManifestDlls()
		{
			var files = Package.Revision?.Manifest?.Files;
			return files?.Any( f => f.Path.StartsWith( ".bin/", StringComparison.OrdinalIgnoreCase ) && f.Path.EndsWith( ".dll", StringComparison.OrdinalIgnoreCase ) ) ?? false;
		}

		internal bool HasCodeArchives()
		{
			return FileSystem.FindFile( "/", "*.cll", true ).Any();
		}

		/// <summary>
		/// Fallback for remote packages that ship code archives (.cll) but no precompiled dlls.
		/// Compiles the archives locally and mounts the resulting assemblies onto
		/// <see cref="AssemblyFileSystem"/>, matching how <see cref="DownloadCompiledDllAsync"/>
		/// exposes backend dlls, so the normal load path picks them up.
		/// </summary>
		internal Task<bool> CompileCodeArchive()
		{
			if ( Application.IsStandalonePanelBuild ) throw new NotSupportedException( "Standalone panel builds do not compile package code." );
			return CompileCodeArchiveCore();
		}

		async Task<bool> CompileCodeArchiveCore()
		{
			// get all the code archives
			var codeArchives = FileSystem.FindFile( "/", "*.cll", true ).ToArray();

			// It's okay for packages not to have code archives, but return as a fail
			if ( codeArchives.Length == 0 )
				return false;

			var analytic = new Api.Events.EventRecord( "package.compile" );
			analytic.SetValue( "package", Package.FullIdent );
			analytic.SetValue( "version", Package.Revision?.VersionId );
			analytic.SetValue( "archives", codeArchives );

			using var group = new CompileGroup( Package.Ident ) { IsRuntime = !Application.IsEditor, OptimizeArchives = Project.IsRetailGameClient };
			group.ReferenceProvider = this;

			using ( analytic.ScopeTimer( "LoadArchives" ) )
			{
				foreach ( var file in codeArchives )
				{
					var bytes = await FileSystem.ReadAllBytesAsync( file );
					if ( bytes is null || bytes.Length <= 1 )
						throw new System.Exception( "Couldn't load code archive - error opening" );
					// Deserialize to a code archive
					var archive = new CodeArchive( bytes );

					// Create a compiler for it
					var compiler = group.GetOrCreateCompiler( archive.CompilerName );
					Project.ConfigureAssemblyCache( compiler );
					compiler.UpdateFromArchive( archive, bytes );
					LoadingScreen.Subtitle = System.IO.Path.GetFileName( file );
					await Task.Yield();
				}
			}

			// Compile that bad boy
			using ( analytic.ScopeTimer( "Compile" ) )
			{
				LoadingScreen.Subtitle = null;
				await group.BuildAsync();
				await Task.Yield();
			}

			if ( !group.BuildResult.Success )
			{
				// Add an analytic so we can track these failures on the backend
				var er = new Api.Events.EventRecord( "package.compile.error" );
				er.SetValue( "package", Package.FullIdent );
				er.SetValue( "version", Package.Revision?.VersionId );
				er.SetValue( "errors", group.BuildResult.BuildDiagnosticsString( Microsoft.CodeAnalysis.DiagnosticSeverity.Error ) );
				er.Submit();

				return false;
			}

			analytic.SetValue( "Diagnostics", group.BuildResult.Diagnostics
												.Where( x => x.Severity > Microsoft.CodeAnalysis.DiagnosticSeverity.Warning )
												.Select( x => new
												{
													x.Severity,
													FilePath = x.Location.GetLineSpan().Path,
													x.Location?.GetLineSpan().StartLinePosition,
													Message = x.GetMessage()
												} )
												.ToArray() );

			// Should be successful
			Assert.True( group.BuildResult.Success );

			using ( analytic.ScopeTimer( "Write" ) )
			{
				var memFs = new MemoryFileSystem();
				// Copy the compiled assemblies to the assembly filesystem, flat, so they load
				// exactly like manifest-downloaded precompiled dlls.
				foreach ( var assembly in group.BuildResult.Output )
				{
					Log.Trace( $"WRITE {assembly.Compiler.AssemblyName}.dll" );
					memFs.WriteAllBytes( $"{assembly.Compiler.AssemblyName}.dll", assembly.AssemblyData );
					LoadingScreen.Subtitle = assembly.Compiler.AssemblyName;
					await Task.Yield();
				}

				AssemblyFileSystem ??= new AggregateFileSystem();
				AssemblyFileSystem.Mount( memFs );
			}

			LoadingScreen.Subtitle = null;

			analytic.Submit();

			return true;
		}

		private void Mount( bool reloadResources = true )
		{
			MountedFileSystem.Mount( FileSystem );
			Interlocked.Increment( ref MountGeneration );

			if ( reloadResources )
			{
				// Reload any already resident resources with the ones we've just mounted
				NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			}

			// Sandbox.FileSystem.Mounted.Mount( FileSystem );

			// this only makes sense if the package is a local package
			// Engine.SearchPath.Add( AbsolutePath, "GAME", true );
		}

		/// <summary>
		/// Called to unmount and remove this package from being active
		/// </summary>
		public void Delete( bool reloadResources = true )
		{
			Interlocked.Increment( ref MountGeneration );

			DisposeFileSystems();
			if ( reloadResources )
				NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		}

		internal void DisposeFileSystems()
		{
			FileSystem?.Dispose();
			FileSystem = default;

			ContentFileSystem?.Dispose();
			ContentFileSystem = null;

			AssemblyFileSystem?.Dispose();
			AssemblyFileSystem = null;

			// Ours as well - for a local package these are wrappers around the project's
			// filesystems, and the project keeps those
			settingsFolder?.Dispose();
			localizationFolder?.Dispose();
			settingsFolder = localizationFolder = null;
			ProjectSettings?.Dispose();
			ProjectSettings = null;

			Localization?.Dispose();
			Localization = null;
		}

		/// <summary>
		/// Is this one of a local project's assemblies built without the access check: tools, editor code,
		/// standalone-only games, or anything loaded precompiled? Code from remote packages is checked on
		/// the assumption that every package.* assembly it can reach was too.
		/// </summary>
		internal static bool IsUncheckedLocalAssembly( ActivePackage package, string assemblyName )
		{
			if ( package.Package is not LocalPackage local )
				return false;

			return IsUncheckedAssembly( package.AssemblyFileSystem, local.Compiler, assemblyName );
		}

		internal static bool IsUncheckedAssembly( BaseFileSystem assemblies, Compiler compiler, string assemblyName )
		{
			// Projects keep their assemblies under /.bin, so look anywhere like Lookup does
			if ( assemblies?.FindFile( "/", $"{assemblyName}.dll", true ).Any() != true )
				return false;

			return compiler is null
				|| !string.Equals( compiler.AssemblyName, assemblyName, StringComparison.OrdinalIgnoreCase )
				|| !compiler.GetConfiguration().Whitelist;
		}

		public Microsoft.CodeAnalysis.PortableExecutableReference Lookup( string reference )
		{
			if ( Application.IsStandalonePanelBuild ) throw new NotSupportedException( "Standalone panel builds do not resolve compiler references." );

			// we can't do anything unless it's in a package
			if ( !reference.StartsWith( "package." ) )
				return default;

			var targetAssemblyName = $"{reference}.dll";
			Log.Trace( $"ActivePackage: Looking for reference: {targetAssemblyName}" );

			//
			// Do any of the active packages have this dll?
			//
			foreach ( var package in ActivePackages )
			{
				if ( package == this )
					continue;

				// TODO - maybe we should filter to make sure the package has the same tag as us?

				// The access check trusts every package.* assembly, so none of them can be one it never ran on
				if ( IsUncheckedLocalAssembly( package, reference ) )
					continue;

				var found = package.AssemblyFileSystem.FindFile( "/", targetAssemblyName, true ).FirstOrDefault();
				if ( found == null ) continue;

				var bytes = package.AssemblyFileSystem.ReadAllBytes( found ).ToArray();
				return Microsoft.CodeAnalysis.MetadataReference.CreateFromImage( bytes );
			}

			return default;
		}
	}
}
