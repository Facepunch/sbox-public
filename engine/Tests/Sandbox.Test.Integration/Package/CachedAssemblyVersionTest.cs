using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.IO;

namespace PackageTests;

/// <summary>
/// Check package loading when separate compiler processes stamped two DLLs with the same version.
/// </summary>
[TestClass]
public class CachedAssemblyVersionTest
{
	static byte[] Compile( string name, string source, params MetadataReference[] extra )
	{
		var references = extra.Append( MetadataReference.CreateFromFile( typeof( object ).Assembly.Location ) );
		var compilation = CSharpCompilation.Create( name, [CSharpSyntaxTree.ParseText( source )], references, new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );
		using var output = new MemoryStream();
		var result = compilation.Emit( output );
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		return output.ToArray();
	}

	/// <summary>
	/// Rejoining a previous build binds its dependent assembly to the currently loaded image.
	/// </summary>
	[TestMethod]
	public void SameVersionDependencyFollowsActivePackage()
	{
		const string name = "package.cache.versiontest";
		const string consumerName = "package.cache.versionconsumer";
		var first = Compile( name, "public class Value { public static int Get() => 1; }" );
		var second = Compile( name, "public class Value { public static int Get() => 2; }" );
		var consumer = Compile( consumerName, "public class Reader { public static int Read() => Value.Get(); }", MetadataReference.CreateFromImage( first ) );

		using var loader = new PackageLoader( "Cached assembly versions", GetType().Assembly );
		using var enroller = loader.CreateEnroller( "versions" );

		foreach ( var (dependency, expected) in new[] { (first, 1), (second, 2), (first, 1) } )
		{
			using var source = new MemoryStream( dependency );
			using var caller = new MemoryStream( consumer );
			Assert.IsTrue( enroller.LoadAssemblyFromStream( name, source ) );
			Assert.IsTrue( enroller.LoadAssemblyFromStream( consumerName, caller ) );
			loader.Tick();
			var reader = enroller.GetLoadedAssemblies().Single( x => x.Name == consumerName ).Assembly.GetType( "Reader" );
			Assert.AreEqual( expected, reader.GetMethod( "Read" ).Invoke( null, null ) );
		}
	}
}
