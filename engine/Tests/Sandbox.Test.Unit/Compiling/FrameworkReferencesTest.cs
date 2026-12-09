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
