using System.Collections.Generic;
using System.IO;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox;

namespace CompilingTests.CodeAccess;

// A dependant is compiled against one package's assembly and bound to it by name alone,
// so two mounted packages can't both carry an assembly of that name.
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
			TypeName = "game",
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
	public async Task OwnCodeArchive_Compiles()
	{
		var first = PrepareCode( "first", Archive( "fixture.first", "public static class First { }" ) );

		Assert.IsTrue( await first.CompileCodeArchive() );
		Assert.IsTrue( first.AssemblyFileSystem.FileExists( "package.fixture.first.dll" ) );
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
