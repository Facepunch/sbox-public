using System.IO;

namespace CompilingTests;

[TestClass]
public class FrameworkReferencesTest
{
	/// <summary>
	/// Two compilers in separate groups get the same reference to a loaded assembly, not a copy of its image each.
	/// </summary>
	[TestMethod]
	public async Task CompilersShareReferences()
	{
		var codePath = Path.GetFullPath( "Data/code/base" );
		using var groupA = new CompileGroup( "TestA" );
		using var groupB = new CompileGroup( "TestB" );
		var a = groupA.CreateCompiler( "a", codePath, new Compiler.Configuration() );
		var b = groupB.CreateCompiler( "b", codePath, new Compiler.Configuration() );

		var archive = new CodeArchive();
		archive.References.Add( "Sandbox.Engine" );
		archive.References.Add( "Sandbox.System" );

		var fromA = await a.BuildReferencesAsync( archive );
		var fromB = await b.BuildReferencesAsync( archive );

		var engineA = fromA.Single( x => Path.GetFileName( x.FilePath ) == "Sandbox.Engine.dll" );
		var engineB = fromB.Single( x => Path.GetFileName( x.FilePath ) == "Sandbox.Engine.dll" );
		Assert.AreSame( engineA, engineB );
		Assert.AreSame( FrameworkReferences.FindByName( "Sandbox.System" ), FrameworkReferences.FindByName( "Sandbox.System" ) );
	}

	/// <summary>
	/// A platform image uses the same reference as ProjectBuild only when it matches the portable IL.
	/// </summary>
	[TestMethod]
	public void ReadyToRunUsesMatchingIL()
	{
		var root = Directory.CreateTempSubdirectory();
		try
		{
			var bin = Path.Combine( root.FullName, "bin" );
			var il = Path.Combine( Directory.CreateDirectory( Path.Combine( bin, "managed" ) ).FullName, "Test.dll" );
			var image = Path.Combine( Directory.CreateDirectory( Path.Combine( bin, "win64", "managed" ) ).FullName, "Test.dll" );
			var assembly = typeof( FrameworkReferencesTest ).Assembly;
			File.Copy( assembly.Location, image );
			var id = assembly.ManifestModule.ModuleVersionId;
			Assert.AreSame( FrameworkReferences.FromFile( image ), FrameworkReferences.FromAssembly( image, id ) );
			File.Copy( assembly.Location, il );
			Assert.AreSame( FrameworkReferences.FromFile( il ), FrameworkReferences.FromAssembly( image, id ) );
			Assert.AreSame( FrameworkReferences.FromFile( image ), FrameworkReferences.FromAssembly( image, System.Guid.NewGuid() ) );
		}
		finally
		{
			root.Delete( true );
		}
	}

	/// <summary>
	/// A file that changes on disk (a rebuild) is read again.
	/// </summary>
	[TestMethod]
	public void ChangedFileIsReadAgain()
	{
		var source = typeof( FrameworkReferencesTest ).Assembly.Location;
		var path = Path.Combine( Path.GetTempPath(), $"frameworkreferences-{System.Guid.NewGuid():N}.dll" );
		File.Copy( source, path );
		try
		{
			var first = FrameworkReferences.FromFile( path );
			Assert.AreSame( first, FrameworkReferences.FromFile( path ) );

			File.SetLastWriteTimeUtc( path, File.GetLastWriteTimeUtc( path ).AddMinutes( 1 ) );
			var second = FrameworkReferences.FromFile( path );
			Assert.AreNotSame( first, second );
			Assert.AreSame( second, FrameworkReferences.FromFile( path ) );
		}
		finally
		{
			File.Delete( path );
		}
	}
}
