using System.Collections.Generic;
using System.IO;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox;

namespace CompilingTests.CodeAccess;

// A dependant is compiled against one package's assembly and bound to it by name alone,
// so two mounted packages can't both carry an assembly of that name. A later package that bundles
// a library an earlier one owns compiles against the owner's copy instead of its own.
[TestClass]
[DoNotParallelize]
public class SharedAssemblyNameTest
{
	readonly List<PackageManager.ActivePackage> prepared = [];

	static PackageLoadOptions Options( Package package ) => new( package.FullIdent, "shared-name-test" ) { ReloadResources = false };

	// Installing downloads through the native engine, so build what an install hands to Activate
	PackageManager.ActivePackage Prepare( string ident, params string[] assemblies )
	{
		var package = new RemotePackage
		{
			Org = new Package.Organization { Ident = "fixture" },
			Ident = ident,
			TypeName = "library",
			Version = new PackageRevision()
		};

		var dlls = new MemoryFileSystem();
		foreach ( var name in assemblies )
			dlls.WriteAllBytes( $"{name}.dll", [0] );

		var assemblyFiles = new AggregateFileSystem();
		assemblyFiles.Mount( dlls );

		var active = new PackageManager.ActivePackage();
		Set( active, nameof( active.Package ), package );
		Set( active, nameof( active.FileSystem ), new AggregateFileSystem() );
		Set( active, nameof( active.AssemblyFileSystem ), assemblyFiles );
		prepared.Add( active );

		return active;
	}

	PackageManager.ActivePackage PrepareCode( string ident, params byte[][] archives )
	{
		var active = Prepare( ident );

		var files = new MemoryFileSystem();
		files.CreateDirectory( ".bin" );
		for ( var i = 0; i < archives.Length; i++ )
			files.WriteAllBytes( $".bin/{i}.cll", archives[i] );

		active.FileSystem.Mount( files );
		return active;
	}

	static byte[] Archive( string name, string source, params string[] references )
	{
		var config = new Compiler.Configuration();
		config.Clean();

		var archive = new CodeArchive { CompilerName = name, Configuration = config };
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( source, config.GetParseOptions(), "/Code.cs" ) );
		archive.FileMap["/Code.cs"] = "Code.cs";

		foreach ( var reference in (string[])["Sandbox.System", "Sandbox.Engine", .. references] )
			archive.References.Add( reference );

		return archive.Serialize();
	}

	static byte[] Library( string member ) =>
		Archive( "fixture.shared", $"public static class Shared {{ public static int {member}() => 1; }}" );

	static byte[] Dependant( string member ) =>
		Archive( "fixture.second", $"public static class Second {{ public static int Run() => Shared.{member}(); }}", "package.fixture.shared" );

	static void Set( PackageManager.ActivePackage target, string property, object value ) =>
		typeof( PackageManager.ActivePackage ).GetProperty( property ).SetValue( target, value );

	static int Owners( string assembly ) => PackageManager.ActivePackages.Count( x => x.AssemblyFileSystem?.FileExists( $"{assembly}.dll" ) == true );

	[TestCleanup]
	public void Cleanup()
	{
		foreach ( var active in prepared )
		{
			if ( PackageManager.ActivePackages.Remove( active ) )
				active.Delete( reloadResources: false );
			else
				active.DisposeFileSystems();
		}
	}

	[TestMethod]
	public void SecondPackage_WithMountedAssemblyName_IsRefused()
	{
		var first = Prepare( "first", "package.fixture.shared" );
		var second = Prepare( "second", "package.fixture.second", "package.fixture.shared" );

		first.Activate( Options( first.Package ) );
		Assert.ThrowsException<InvalidDataException>( () => second.Activate( Options( second.Package ) ) );

		Assert.IsFalse( PackageManager.ActivePackages.Contains( second ) );
		Assert.AreEqual( 1, Owners( "package.fixture.shared" ) );
		Assert.AreEqual( 0, Owners( "package.fixture.second" ) );
	}

	[TestMethod]
	public async Task SecondPackage_BundlingAMountedLibrary_CompilesAgainstTheOwnersCopy()
	{
		var first = PrepareCode( "first", Library( "InOwnersCopy" ) );
		Assert.IsTrue( await first.CompileCodeArchive() );
		first.Activate( Options( first.Package ) );

		var second = PrepareCode( "second", Library( "InSecondsCopy" ), Dependant( "InOwnersCopy" ) );
		Assert.IsTrue( await second.CompileCodeArchive() );
		second.Activate( Options( second.Package ) );

		Assert.IsTrue( PackageManager.ActivePackages.Contains( second ) );
		Assert.IsTrue( first.AssemblyFileSystem.FileExists( "package.fixture.shared.dll" ) );
		Assert.IsFalse( second.AssemblyFileSystem.FileExists( "package.fixture.shared.dll" ) );
		Assert.IsTrue( second.AssemblyFileSystem.FileExists( "package.fixture.second.dll" ) );
	}

	[TestMethod]
	public async Task SecondPackage_NeedingItsOwnLibraryCopy_GetsNoCode()
	{
		var first = PrepareCode( "first", Library( "InOwnersCopy" ) );
		Assert.IsTrue( await first.CompileCodeArchive() );
		first.Activate( Options( first.Package ) );

		var second = PrepareCode( "second", Library( "InSecondsCopy" ), Dependant( "InSecondsCopy" ) );
		Assert.IsFalse( await second.CompileCodeArchive() );
		second.Activate( Options( second.Package ) );

		Assert.AreEqual( 1, Owners( "package.fixture.shared" ) );
		Assert.AreEqual( 0, Owners( "package.fixture.second" ) );
	}

	[TestMethod]
	public async Task Library_MountedAfterAPackageThatBundlesIt_KeepsTheOwnersCopy()
	{
		var first = PrepareCode( "first", Library( "InOwnersCopy" ) );
		Assert.IsTrue( await first.CompileCodeArchive() );
		first.Activate( Options( first.Package ) );

		var library = PrepareCode( "shared", Library( "InSecondsCopy" ) );
		Assert.IsTrue( await library.CompileCodeArchive() );
		library.Activate( Options( library.Package ) );

		Assert.IsTrue( PackageManager.ActivePackages.Contains( library ) );
		Assert.AreEqual( 1, Owners( "package.fixture.shared" ) );
	}

	[TestMethod]
	public async Task NewRevision_BundlingItsOwnLibrary_CompilesItsOwnCopy()
	{
		var first = PrepareCode( "first", Library( "InOwnersCopy" ) );
		Assert.IsTrue( await first.CompileCodeArchive() );
		first.Activate( Options( first.Package ) );

		var update = PrepareCode( "first", Library( "InSecondsCopy" ), Dependant( "InSecondsCopy" ) );
		Assert.IsTrue( await update.CompileCodeArchive() );
		update.Activate( Options( update.Package ) );

		Assert.IsFalse( PackageManager.ActivePackages.Contains( first ) );
		Assert.IsTrue( update.AssemblyFileSystem.FileExists( "package.fixture.shared.dll" ) );
	}

	[TestMethod]
	public void BackendDlls_CarryingAMountedAssemblyName_AreNotUsed()
	{
		var first = Prepare( "first", "package.fixture.shared" );
		first.Activate( Options( first.Package ) );

		var second = Prepare( "second" );
		var bundled = new MemoryFileSystem();
		bundled.WriteAllBytes( "package.fixture.second.dll", [0] );
		bundled.WriteAllBytes( "package.fixture.shared.dll", [0] );
		var own = new MemoryFileSystem();
		own.WriteAllBytes( "package.fixture.second.dll", [0] );

		Assert.IsTrue( second.CarriesAnOwnedAssembly( bundled ) );
		Assert.IsFalse( second.CarriesAnOwnedAssembly( own ) );
		Assert.IsFalse( first.CarriesAnOwnedAssembly( bundled ) );
	}

	[TestMethod]
	public void NewRevision_OfTheSamePackage_ReplacesIt()
	{
		var first = Prepare( "first", "package.fixture.shared" );
		var update = Prepare( "first", "package.fixture.shared" );

		first.Activate( Options( first.Package ) );
		update.Activate( Options( update.Package ) );

		Assert.IsFalse( PackageManager.ActivePackages.Contains( first ) );
		Assert.IsTrue( PackageManager.ActivePackages.Contains( update ) );
		Assert.AreEqual( 1, Owners( "package.fixture.shared" ) );
	}

	[TestMethod]
	public void DistinctAssemblyNames_Mount()
	{
		var first = Prepare( "first", "package.fixture.first" );
		var second = Prepare( "second", "package.fixture.second" );
		var content = Prepare( "content" );

		first.Activate( Options( first.Package ) );
		second.Activate( Options( second.Package ) );
		content.Activate( Options( content.Package ) );

		Assert.AreEqual( 1, Owners( "package.fixture.first" ) );
		Assert.AreEqual( 1, Owners( "package.fixture.second" ) );
		Assert.IsTrue( PackageManager.ActivePackages.Contains( content ) );
	}
}
