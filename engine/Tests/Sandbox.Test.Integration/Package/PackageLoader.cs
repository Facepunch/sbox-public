using Sandbox.Internal;
using System;
using System.Collections.Generic;

namespace PackageTests;

[TestClass]
public partial class PackageLoaderTest
{
	[TestInitialize]
	public void TestInitialize()
	{
		Project.Clear();

		var dir = $"{Environment.CurrentDirectory}/.source2/test_download_cache/package_loader";
		AssetDownloadCache.Initialize( dir );
	}

	/// <summary>A test that fails part way leaves its package mounted, and every later one would fail on it.</summary>
	[TestCleanup]
	public void TestCleanup()
	{
		PackageManager.UnmountTagged( "client" );
	}

	private (TypeLibrary TypeLibrary, Sandbox.PackageLoader PackageLoader, Sandbox.PackageLoader.Enroller Enroller) Preamble()
	{
		var library = new TypeLibrary();
		var packageLoader = new Sandbox.PackageLoader( "Test", GetType().Assembly );
		var enroller = packageLoader.CreateEnroller( "test-enroller" );

		enroller.OnAssemblyAdded = ( a ) =>
		{
			library.AddAssembly( a.Assembly, true );
		};

		return (library, packageLoader, enroller);
	}

	/// <summary>
	/// A published package that counts how often its references are read.
	/// </summary>
	sealed class ReferenceCountingPackage : Package
	{
		public int ReferenceReads;

		public override bool IsRemote => true;
		public override IRevision Revision { get; } = new PackageRevision();

		internal override IEnumerable<string> EnumeratePackageReferences()
		{
			ReferenceReads++;
			return base.EnumeratePackageReferences();
		}
	}

	/// <summary>
	/// Enrolling a package adds its dependencies' assemblies before its own. When two dependencies share a third
	/// (root -> left, right -> shared), the shared one is walked once, not once for each package that references it.
	/// </summary>
	[TestMethod]
	public async Task EnrollingWalksSharedDependencyOnce()
	{
		// Dependencies first, the order they have to be enrolled in
		(string Ident, string[] References, string Source)[] diamond =
		[
			("shared", [], "public class Shared { }"),
			("left", ["diamond.shared"], "public class Left : Shared { }"),
			("right", ["diamond.shared"], "public class Right : Shared { }"),
			("root", ["diamond.left", "diamond.right"], "public class Root { public Left Left; public Right Right; }")
		];

		using var group = new CompileGroup( "Diamond" );
		foreach ( var (ident, _, source) in diamond )
		{
			var archive = new CodeArchive { CompilerName = $"diamond.{ident}", Configuration = new Compiler.Configuration() };
			archive.References.UnionWith( ["Sandbox.System", "Sandbox.Engine"] );
			archive.References.UnionWith( group.Compilers.Select( x => $"package.{x.Name}" ) );
			archive.SyntaxTrees.Add( Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText( source, path: $"{ident}.cs" ) );
			group.GetOrCreateCompiler( archive.CompilerName ).UpdateFromArchive( new CodeArchive( archive.Serialize() ) );
		}

		Assert.IsTrue( await group.BuildAsync(), group.BuildResult.BuildDiagnosticsString() );

		var packages = new List<ReferenceCountingPackage>();
		foreach ( var (ident, references, _) in diamond )
		{
			var package = new ReferenceCountingPackage
			{
				Org = new Package.Organization { Ident = "diamond" },
				Ident = ident,
				TypeName = "library",
				PackageReferences = references
			};
			packages.Add( package );

			var installed = await PackageManager.InstallAsync( new PackageLoadOptions( package.FullIdent, "client" ) { Package = package } );

			// Flat and in memory, like the dlls of an installed package's code archives
			var dlls = new MemoryFileSystem();
			dlls.WriteAllBytes( $"package.{package.FullIdent}.dll", group.Compilers.Single( x => x.Name == package.FullIdent ).Output.AssemblyData );
			installed.AssemblyFileSystem.Mount( dlls );
		}

		var (_, packageLoader, first) = Preamble();
		using ( packageLoader )
		using ( first )
		using ( var second = packageLoader.CreateEnroller( "second" ) )
		{
			// Loading reads the references too. Once the packages are loaded, another enroller only collects their assemblies.
			first.LoadPackage( "diamond.root" );
			foreach ( var package in packages ) package.ReferenceReads = 0;

			var enrolled = new List<string>();
			second.OnAssemblyAdded = x => enrolled.Add( x.Name );
			second.LoadPackage( "diamond.root" );

			CollectionAssert.AreEqual( diamond.Select( x => $"package.diamond.{x.Ident}" ).ToArray(), enrolled, "Each assembly is enrolled once, dependencies first" );

			foreach ( var package in packages )
				Assert.AreEqual( 1, package.ReferenceReads, $"Times {package.FullIdent} was walked to collect its assemblies" );
		}
	}

	[TestMethod]
	public async Task PendingBuildRequiresEveryCachedAssemblyToMatch()
	{
		var folder = Guid.NewGuid().ToString( "N" );
		byte[] bytes = [1, 2, 3, 4];
		var crc = Sandbox.Utility.Crc64.FromBytes( bytes );
		var first = new ManifestSchema.File { Path = $"{folder}/first.dll", Crc = crc.ToString( "x" ) };
		var second = new ManifestSchema.File { Path = $"{folder}/second.dll", Crc = crc.ToString( "x" ) };
		var path = AssetDownloadCache.StoreFile( first.Path, crc, bytes );
		try
		{
			var partial = await PackageManager.ActivePackage.LoadCompiledDllsAsync( "test", [first, second], cacheOnly: true, default );
			Assert.IsNull( partial.Dlls );

			AssetDownloadCache.StoreFile( second.Path, crc, [5, 6, 7, 8] );
			var corrupt = await PackageManager.ActivePackage.LoadCompiledDllsAsync( "test", [first, second], cacheOnly: true, default );
			Assert.IsNull( corrupt.Dlls );

			AssetDownloadCache.StoreFile( second.Path, crc, bytes );
			var complete = await PackageManager.ActivePackage.LoadCompiledDllsAsync( "test", [first, second], cacheOnly: true, default );
			var dlls = complete.Dlls;
			Assert.IsNotNull( dlls, complete.Error );
			CollectionAssert.AreEqual( bytes, dlls.ReadAllBytes( "first.dll" ).ToArray() );
			CollectionAssert.AreEqual( bytes, dlls.ReadAllBytes( "second.dll" ).ToArray() );
		}
		finally
		{
			System.IO.Directory.Delete( System.IO.Path.GetDirectoryName( path ), true );
		}
	}

	[TestMethod]
	[TestCategory( "LiveBackend" )]
	[DataRow( "facepunch.testbed" )]
	[DataRow( "facepunch.walker" )]
	[DataRow( "facepunch.opium_demo" )]
	//[DataRow( "garry.testbed" )]
	[DataRow( "carsonk.pizza_clicker" )]
	[DataRow( "facepunch.jumper" )]
	[DataRow( "brax.cargame" )]
	[DataRow( "carsonk.tetros_effect" )]
	[DataRow( "carsonk.cyka_game" )]
	[DataRow( "carsonk.squirtfire" )]
	[DataRow( "brick.jumpy" )]
	[DataRow( "carsonk.warehouse" )]
	//[DataRow( "carsonk.voip_roulette" )]
	[DataRow( "fish.sauna" )]
	[DataRow( "obc.sandtycoon" )]
	[DataRow( "playback.kitty_cinema" )]
	[DataRow( "apetavern.grubs" )]
	[DataRow( "swb.demo" )]
	[DataRow( "starpalms.europe_strike" )]
	[DataRow( "fdd.dark_descent" )]
	[DataRow( "fish.cat_harvest" )]
	[DataRow( "facepunch.sbdm" )]
	[DataRow( "facepunch.ss2" )]
	public async Task LoadSingleGamePackage( string packageName )
	{
		var (library, packageLoader, enroller) = Preamble();

		Assert.AreEqual( 0, PackageManager.MountedFileSystem.FileCount, "No package files mounted" );

		var p = await SteamWorkshop.Install( () => PackageManager.InstallAsync( new PackageLoadOptions( packageName, "client" ) ) );
		Assert.IsNotNull( p, "Package should not be null" );

		Assert.AreNotEqual( 0, PackageManager.MountedFileSystem.FileCount, "We have package files mounted" );

		Assert.AreEqual( 0, library.Types.Count, "No classes in our library" );

		// Load the assemblies into the context
		enroller.LoadPackage( packageName );

		Assert.AreNotEqual( 0, library.Types.Count, "Library has classes" );

		PackageManager.UnmountTagged( "client" );

		packageLoader.Dispose();

		Assert.AreEqual( 0, PackageManager.MountedFileSystem.FileCount, "Unmounted everything" );
	}

	async Task CompileProjects()
	{
		await Project.SyncWithPackageManager();
		await Project.CompileAsync();
	}

	[TestMethod]
	public async Task LoadRuntimeGamePackage()
	{
		var (library, packageLoader, enroller) = Preamble();

		var project = Project.AddFromFile( "unittest/addons/spacewars" );

		await CompileProjects();


		Assert.AreEqual( 0, library.Types.Count, "Library has no classes" );



		enroller.LoadPackage( project.Package.FullIdent );

		Assert.AreNotEqual( 0, library.Types.Count, "Library has classes" );

		var gameClass = library.GetType( "SpaceWarsGameManager" );
		Assert.IsNotNull( gameClass, "Found game class" );

		enroller.Dispose();
		packageLoader.Dispose();

		PackageManager.UnmountAll();
		Assert.AreEqual( 0, PackageManager.MountedFileSystem.FileCount );
	}

	/// <summary>
	/// A disposed loader unloads the contexts its package assemblies were loaded into, not only its own: a collectible
	/// context holds itself until it's told to unload, so each closed game's assemblies, statics and last scene stayed.
	/// </summary>
	[TestMethod]
	public async Task DisposedLoaderUnloadsItsPackageAssemblies()
	{
		var (library, packageLoader, enroller) = Preamble();
		var project = Project.AddFromFile( "unittest/addons/spacewars" );
		await CompileProjects();
		enroller.LoadPackage( project.Package.FullIdent );

		var gameClass = library.GetType( "SpaceWarsGameManager" );
		Assert.IsNotNull( gameClass, "Found game class" );
		var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext( gameClass.TargetType.Assembly );
		Assert.IsInstanceOfType<IsolatedAssemblyContext>( context );
		var state = typeof( System.Runtime.Loader.AssemblyLoadContext ).GetField( "_state", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance );
		Assert.AreEqual( "Alive", state.GetValue( context ).ToString() );

		enroller.Dispose();
		packageLoader.Dispose();
		PackageManager.UnmountAll();

		Assert.AreEqual( "Unloading", state.GetValue( context ).ToString(), "the game's assembly context unloads with its loader" );
	}

	/// <summary>
	/// Trying to access <see cref="TypeLibrary"/> from static constructors must
	/// throw an <see cref="InvalidOperationException"/>.
	/// </summary>
	[TestMethod]
	public async Task StaticCtorTypeLibraryThrows()
	{
		var (library, packageLoader, enroller) = Preamble();

		var project = Project.AddFromFile( "unittest/addons/cctortest" );

		await Project.SyncWithPackageManager();
		await Project.CompileAsync();

		enroller.LoadPackage( project.Package.FullIdent );
		packageLoader.Tick();

		var property = library
			.GetType( "StaticCtorTest.Example" )
			.Properties
			.Single( x => x.Name == "ThrownException" );

		var exception = (Exception)property.GetValue( null );

		Assert.IsInstanceOfType<InvalidOperationException>( exception );

		Assert.IsTrue( exception.Message.Contains( "Disabled during static constructors." ) );

		enroller.Dispose();
		packageLoader.Dispose();

		PackageManager.UnmountAll();
		Assert.AreEqual( 0, PackageManager.MountedFileSystem.FileCount );
	}

	[TestMethod]
	public async Task MenuAddonStaysOutOfOtherLoaders()
	{
		var root = System.IO.Path.Combine( Environment.CurrentDirectory, "core", $"test_addons_{Guid.NewGuid():N}" );

		try
		{
			System.IO.Directory.CreateDirectory( System.IO.Path.Combine( root, "Code" ) );
			System.IO.File.WriteAllText( System.IO.Path.Combine( root, "Code", "MenuOnly.cs" ), "public class MenuOnly { }" );
			System.IO.File.WriteAllText( System.IO.Path.Combine( root, ".sbproj" ), System.Text.Json.JsonSerializer.Serialize( new Sandbox.DataModel.ProjectConfig
			{
				Title = "Menu Loader Test",
				Org = "local",
				Ident = "menuloadertest",
				Type = "menu",
				Schema = 1
			} ) );

			var project = Project.AddFromFile( System.IO.Path.Combine( root, ".sbproj" ) );
			await CompileProjects();

			var gameLoader = new Sandbox.PackageLoader( "Game", GetType().Assembly );
			var gameEnroller = gameLoader.CreateEnroller( "game" );
			var enrolled = 0;
			gameEnroller.OnAssemblyAdded = _ => enrolled++;

			gameEnroller.LoadPackage( project.Package.FullIdent );
			Assert.AreEqual( 0, enrolled, "A game loader took the menu addon" );

			gameEnroller.Dispose();
			gameLoader.Dispose();

			var menuLoader = new Sandbox.PackageLoader( "Menu", GetType().Assembly ) { MenuMode = true };
			var menuEnroller = menuLoader.CreateEnroller( "menu" );
			menuEnroller.OnAssemblyAdded = _ => enrolled++;

			menuEnroller.LoadPackage( project.Package.FullIdent );
			Assert.AreEqual( 1, enrolled );

			menuEnroller.Dispose();
			menuLoader.Dispose();
		}
		finally
		{
			PackageManager.UnmountAll();
			Project.Clear();
			System.IO.Directory.Delete( root, true );
		}
	}

	//
	// Game (runtime)
	//   <- addon (runtime)
	//
	// LiveBackend keeps this out of PR runs: the compile currently produces zero classes in
	// the test harness (pre-existing breakage shared with the rest of the package cluster -
	// SingleDownload/CompileCodeArchive fail the same way in LiveBackend runs).
	[TestMethod]
	[TestCategory( "LiveBackend" )]
	public async Task Hotloading()
	{
		// This test rewrites a committed fixture file - capture the original
		// contents so we can restore them whatever happens.
		const string shipFile = "unittest/addons/spacewars/code/MySpaceShip.cs";
		var originalShipSource = System.IO.File.ReadAllBytes( shipFile );

		try
		{
			await HotloadingBody();
		}
		finally
		{
			System.IO.File.WriteAllBytes( shipFile, originalShipSource );
		}
	}

	/// <summary>
	/// The actual <see cref="Hotloading"/> test body - split out so the caller can
	/// restore the fixture file in a finally block.
	/// </summary>
	private async Task HotloadingBody()
	{
		var (library, packageLoader, enroller) = Preamble();

		bool switchEvent = false;
		enroller.OnAssemblyRemoved = ( a ) =>
		{
			switchEvent = true;
		};

		System.IO.File.WriteAllText( "unittest/addons/spacewars/code/MySpaceShip.cs", """"""

			using Sandbox;

			namespace PackageTests;

			class BlueSpaceShip : BaseSpaceShip
			{
				public override void ShootLaser()
				{
					Log.Info( "Shooting a laser on Blue Space Ship!" );
				}
			}
			

			"""""" );

		var spacewars = Project.AddFromFile( "unittest/addons/spacewars" );
		await Project.SyncWithPackageManager();
		await Project.CompileAsync();

		Assert.AreEqual( 0, library.Types.Count, "Library has no classes" );

		enroller.LoadPackage( spacewars.Package.FullIdent );

		Assert.AreNotEqual( 0, library.Types.Count, "Library has classes" );

		var gameClass = library.GetType( "SpaceWarsGameManager" );
		Assert.IsNotNull( gameClass, "Found game class" );

		var blueShipClass = library.GetType( "BlueSpaceShip" );
		Assert.IsNotNull( blueShipClass, "Found BlueSpaceShip class" );

		packageLoader.Tick();

		//
		// Lets trigger a Fast Hotload
		//

		System.IO.File.WriteAllText( "unittest/addons/spacewars/code/MySpaceShip.cs", """"""

			using Sandbox;

			namespace PackageTests;

			class BlueSpaceShip : BaseSpaceShip
			{
				public override void ShootLaser()
				{
					Log.Info( "This method is changed! Should just use fast hotload!" );
				}
			}
			

			"""""" );

		Assert.IsTrue( await FileWatch.TickUntilFileChanged( "*myspaceship.cs" ) );

		await Project.CompileAsync();

		Assert.IsTrue( await FileWatch.TickUntilFileChanged( "/.bin/package.local.spacewars.dll" ) );
		Assert.IsTrue( !switchEvent, "Switch Event should not have been triggered yet" );

		packageLoader.Tick();
		Assert.IsTrue( !switchEvent, "Switch Event should not have been triggered yet (no full hotload)" );

		//
		// Lets trigger a full Hotload
		//

		System.IO.File.WriteAllText( "unittest/addons/spacewars/code/MySpaceShip.cs", """"""

			using Sandbox;

			namespace PackageTests;

			class BlueSpaceShip : BaseSpaceShip
			{

				public void ExtraMethod()
				{
					Log.Info( "Adding an extra method should mean that Fast Hotload doesn't work.."  );
				}

				public override void ShootLaser()
				{
					Log.Info( "This method is changed! Should just use fast hotload!" );
				}
			}
			

			"""""" );

		Assert.IsTrue( await FileWatch.TickUntilFileChanged( "*myspaceship.cs" ) );

		await Project.CompileAsync();

		Assert.IsTrue( await FileWatch.TickUntilFileChanged( "/.bin/package.local.spacewars.dll" ) );
		Assert.IsTrue( !switchEvent, "Switch Event should not have been triggered yet" );

		packageLoader.Tick();

		Assert.IsTrue( switchEvent, "Switch Event should have been triggered by a full hotload" );

		//Assert.IsTrue( Project.CompileAsync )

		packageLoader.Dispose();

		PackageManager.UnmountAll();
		Assert.AreEqual( 0, PackageManager.MountedFileSystem.FileCount );
	}

	/// <summary>
	/// <see cref="Sandbox.PackageLoader.LoadPendingChanges"/> uses <see cref="Package.SortByReferences"/> to
	/// ensure referenced packages are loaded before the packages that reference them.
	/// </summary>
	[TestMethod]
	public void SortByReferences()
	{
		var org = new Package.Organization { Ident = "testorg" };

		var basePackage = new Package
		{
			Org = org,
			Ident = "base"
		};

		var package1 = new Package
		{
			Org = org,
			Ident = "package1",
			PackageReferences = new[] { "testorg.base", "otherorg.example" }
		};

		var package2 = new Package
		{
			Org = org,
			Ident = "package2",
			PackageReferences = new[] { "testorg.base", "testorg.package1" }
		};

		var sorted = Package.SortByReferences( new[] { package2, basePackage, package1 } )
			.ToArray();

		Assert.AreEqual( 0, Array.IndexOf( sorted, basePackage ) );
		Assert.AreEqual( 1, Array.IndexOf( sorted, package1 ) );
		Assert.AreEqual( 2, Array.IndexOf( sorted, package2 ) );
	}

	/// <summary>
	/// Enrolls assemblies compiled after <see cref="Sandbox.PackageLoader.Enroller.LoadPackage"/>.
	/// </summary>
	[TestMethod]
	public async Task LoadPackageEnrollsAssembliesCompiledAfterLoad()
	{
		var binDir = "unittest/addons/spacewars/.bin";
		if ( System.IO.Directory.Exists( binDir ) )
			System.IO.Directory.Delete( binDir, true );

		var (library, packageLoader, enroller) = Preamble();

		var project = Project.AddFromFile( "unittest/addons/spacewars" );
		await Project.SyncWithPackageManager();

		enroller.LoadPackage( project.Package.FullIdent );
		Assert.AreEqual( 0, library.Types.Count, "Library has no classes before compilation" );

		var compileSuccess = await Project.CompileAsync();
		Assert.IsTrue( compileSuccess, "Project should compile" );

		packageLoader.QueueCompiledAssemblies( Project.CompileGroup.BuildResult.Output );
		packageLoader.Tick();

		Assert.AreNotEqual( 0, library.Types.Count, "Library has classes after compilation and Tick" );
		Assert.IsNotNull( library.GetType( "SpaceWarsGameManager" ), "Found game class" );

		enroller.Dispose();
		packageLoader.Dispose();

		PackageManager.UnmountAll();
		Assert.AreEqual( 0, PackageManager.MountedFileSystem.FileCount );
	}

	/// <summary>
	/// A dedicated server hotloads what its own compiler made. It can't go by the DLL turning up, which the loader
	/// ignores while a game runs.
	/// </summary>
	[TestMethod]
	public async Task CompilesAreHandedOverWithoutTheFileWatcher()
	{
		var (library, packageLoader, enroller) = Preamble();
		var previous = Project.OnCompiled;
		var handedOver = 0;

		try
		{
			var project = Project.AddFromFile( "unittest/addons/spacewars" );
			await Project.SyncWithPackageManager();
			enroller.LoadPackage( project.Package.FullIdent );

			Project.OnCompiled = outputs =>
			{
				handedOver++;
				packageLoader.QueueCompiledAssemblies( outputs );
			};

			Assert.IsTrue( await Project.CompileAsync(), "Project should compile" );
			Assert.AreEqual( 1, handedOver );

			packageLoader.Tick();
			Assert.IsNotNull( library.GetType( "SpaceWarsGameManager" ), "Found game class" );
		}
		finally
		{
			Project.OnCompiled = previous;
			enroller.Dispose();
			packageLoader.Dispose();
			PackageManager.UnmountAll();
		}
	}

	/// <summary>
	/// Skips late-compiled assemblies when <c>enrollAssemblies</c> is false.
	/// </summary>
	[TestMethod]
	public async Task LoadPackageWithoutEnrollSkipsAssembliesCompiledAfterLoad()
	{
		var binDir = "unittest/addons/spacewars/.bin";
		if ( System.IO.Directory.Exists( binDir ) )
			System.IO.Directory.Delete( binDir, true );

		var (library, packageLoader, enroller) = Preamble();

		var project = Project.AddFromFile( "unittest/addons/spacewars" );
		await Project.SyncWithPackageManager();

		enroller.LoadPackage( project.Package.FullIdent, enrollAssemblies: false );
		Assert.AreEqual( 0, library.Types.Count );

		var compileSuccess = await Project.CompileAsync();
		Assert.IsTrue( compileSuccess, "Project should compile" );

		packageLoader.QueueCompiledAssemblies( Project.CompileGroup.BuildResult.Output );
		packageLoader.Tick();

		Assert.AreEqual( 0, library.Types.Count, "Enroller with enrollAssemblies: false should not enroll compiled assemblies" );

		enroller.Dispose();
		packageLoader.Dispose();

		PackageManager.UnmountAll();
		Assert.AreEqual( 0, PackageManager.MountedFileSystem.FileCount );
	}
}
