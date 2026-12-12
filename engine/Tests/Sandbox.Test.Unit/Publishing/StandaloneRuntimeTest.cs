using Editor;
using System;
using System.IO;
using System.Linq;

/// <summary>
/// A standalone export fails rather than ship a .NET runtime it didn't copy whole: the engine's runtime has to have every file
/// its restore placed, and the export's copy every file of it at its length.
/// </summary>
[TestClass]
public class StandaloneRuntimeTest
{
	string root;

	[TestInitialize]
	public void Initialize() => root = Directory.CreateDirectory( Path.Combine( Path.GetTempPath(), $"standalone-runtime-{Guid.NewGuid():N}" ) ).FullName;

	[TestCleanup]
	public void Cleanup()
	{
		try { Directory.Delete( root, true ); }
		catch ( IOException ) { }
	}

	static readonly string[] Files = ["dotnet.exe", "host/fxr/11.0.1/hostfxr.dll", "shared/Microsoft.NETCore.App/11.0.1/System.Private.CoreLib.dll"];

	/// <summary>A runtime as the restore leaves it: bin/dotnet and its marker in bin.</summary>
	string Runtime( string name )
	{
		var bin = Path.Combine( root, name, "bin" );
		var runtime = Path.Combine( bin, "dotnet" );
		foreach ( var file in Files )
		{
			Directory.CreateDirectory( Path.GetDirectoryName( Path.Combine( runtime, file ) ) );
			File.WriteAllBytes( Path.Combine( runtime, file ), new byte[16 + file.Length] );
		}

		File.WriteAllLines( Path.Combine( bin, ".sbox-thirdparty-dotnet-runtime" ),
			Files.Select( file => $"../game/bin/dotnet/{file}" ).Prepend( "dotnet-runtime-v11.0.1 win64 r0" ) );
		return runtime;
	}

	static string Copy( string source, string target )
	{
		foreach ( var file in Directory.EnumerateFiles( source, "*", SearchOption.AllDirectories ) )
		{
			var copy = Path.Combine( target, Path.GetRelativePath( source, file ) );
			Directory.CreateDirectory( Path.GetDirectoryName( copy ) );
			File.Copy( file, copy );
		}

		return target;
	}

	[TestMethod]
	public void EngineRuntime_MissingAFileItsRestorePlaced_IsIncomplete()
	{
		var runtime = Runtime( "engine" );
		Assert.AreEqual( 0, StandaloneExporter.MissingRuntimeFiles( runtime ).Count );

		File.Delete( Path.Combine( runtime, Files[2] ) );
		CollectionAssert.AreEqual( new[] { Files[2] }, StandaloneExporter.MissingRuntimeFiles( runtime ) );
	}

	[TestMethod]
	public void ExportedRuntime_MissingOrShortFiles_AreProblems()
	{
		var source = Runtime( "engine" );
		var target = Copy( source, Path.Combine( root, "export", "bin", "dotnet" ) );
		Assert.AreEqual( 0, StandaloneExporter.RuntimeCopyProblems( source, target ).Count );

		File.Delete( Path.Combine( target, Files[1] ) );
		File.WriteAllBytes( Path.Combine( target, Files[0] ), new byte[3] );
		var problems = StandaloneExporter.RuntimeCopyProblems( source, target );
		Assert.AreEqual( 2, problems.Count, string.Join( "\n", problems ) );
		Assert.IsTrue( problems.Any( p => p.Contains( "hostfxr.dll is missing" ) ), string.Join( "\n", problems ) );
		Assert.IsTrue( problems.Any( p => p.Contains( "dotnet.exe is 3 bytes" ) ), string.Join( "\n", problems ) );

		Directory.Delete( target, true );
		Assert.AreEqual( Files.Length, StandaloneExporter.RuntimeCopyProblems( source, target ).Count, "an export without bin/dotnet" );
	}
}
