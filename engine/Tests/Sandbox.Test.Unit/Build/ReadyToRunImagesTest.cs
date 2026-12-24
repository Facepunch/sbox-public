using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Facepunch.Steps;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BuildTests;

/// <summary>
/// <see cref="ReadyToRunImages"/> against images of one small assembly, made by each crossgen2 on this machine: the runtime build's
/// one a Retail build restores (engine/Tools/thirdparty/crossgen2) and the SDK's stock one in the NuGet cache.
/// </summary>
[TestClass]
public class ReadyToRunImagesTest
{
	static string root;
	static readonly Lazy<string> Il = new( () => CompileIl( Path.Combine( root, "il" ) ) );
	static readonly ConcurrentDictionary<string, Lazy<string>> Images = new();

	static string Image( string compiler ) => Images.GetOrAdd( compiler, path => new Lazy<string>( () =>
		Compile( path, Il.Value, Path.Combine( root, Guid.NewGuid().ToString( "N" ) ) ) ) ).Value;

	[ClassInitialize]
	public static void Initialize( TestContext context ) => root = Directory.CreateDirectory( Path.Combine( Path.GetTempPath(), $"r2rimages-{Guid.NewGuid():N}" ) ).FullName;

	[ClassCleanup]
	public static void Cleanup()
	{
		try { Directory.Delete( root, true ); }
		catch ( IOException ) { }
		catch ( UnauthorizedAccessException ) { }
	}

	static string EngineCrossgen2()
	{
		var dir = new DirectoryInfo( AppContext.BaseDirectory );
		while ( dir is not null && !Directory.Exists( Path.Combine( dir.FullName, "engine", "Tools" ) ) )
			dir = dir.Parent;

		var exe = dir is null ? null : Path.Combine( dir.FullName, "engine", "Tools", "thirdparty", "crossgen2", "tools", "crossgen2.exe" );
		return OperatingSystem.IsWindows() && File.Exists( exe ) ? exe : null;
	}

	static string StockCrossgen2()
	{
		var packages = Environment.GetEnvironmentVariable( "NUGET_PACKAGES" ) ?? Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.UserProfile ), ".nuget", "packages" );
		var pack = Path.Combine( packages, "microsoft.netcore.app.crossgen2.win-x64" );
		if ( !OperatingSystem.IsWindows() || !Directory.Exists( pack ) )
			return null;

		return Directory.GetDirectories( pack )
			.Select( version => Path.Combine( version, "tools", "crossgen2.exe" ) )
			.Where( File.Exists )
			.OrderByDescending( exe => FileVersionInfo.GetVersionInfo( exe ).FileVersion )
			.FirstOrDefault();
	}

	/// <summary>A small IL assembly, in <paramref name="dir"/>.</summary>
	static string CompileIl( string dir )
	{
		Directory.CreateDirectory( dir );
		var source = "public static class Probe { public static int Sum( int[] values ) { var sum = 0; foreach ( var v in values ) sum += v; return sum; } }";
		var framework = Path.GetDirectoryName( typeof( object ).Assembly.Location );
		var compilation = CSharpCompilation.Create( "R2RProbe", [CSharpSyntaxTree.ParseText( source )],
			Directory.GetFiles( framework, "System.*.dll" ).Where( IsManaged ).Select( f => MetadataReference.CreateFromFile( f ) ),
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ).WithOptimizationLevel( OptimizationLevel.Release ) );

		var il = Path.Combine( dir, "R2RProbe.dll" );
		var emit = compilation.Emit( il );
		Assert.IsTrue( emit.Success, string.Join( "\n", emit.Diagnostics ) );
		return il;
	}

	static bool IsManaged( string file )
	{
		using var pe = new System.Reflection.PortableExecutable.PEReader( File.OpenRead( file ) );
		return pe.HasMetadata;
	}

	/// <summary>An image of <paramref name="il"/> made by <paramref name="crossgen2"/>, in <paramref name="dir"/>.</summary>
	static string Compile( string crossgen2, string il, string dir )
	{
		Directory.CreateDirectory( dir );
		var image = Path.Combine( dir, Path.GetFileName( il ) );
		var framework = Path.GetDirectoryName( typeof( object ).Assembly.Location );
		var start = new ProcessStartInfo( crossgen2 ) { RedirectStandardOutput = true, RedirectStandardError = true };
		foreach ( var arg in new[] { il, "-o", image, "-r", Path.Combine( framework, "*.dll" ), "--targetos:windows", "--targetarch:x64", "-O" } )
			start.ArgumentList.Add( arg );

		using var process = Process.Start( start );
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.AreEqual( 0, process.ExitCode, $"{crossgen2}: {output.Result}{error}" );
		return image;
	}

	[TestMethod]
	public void Il_HasNoCompilerIdentifier()
	{
		Assert.IsNull( ReadyToRunImages.CompilerIdentifier( Il.Value ) );
	}

	[TestMethod]
	public void EachCrossgen2_WritesItsOwnIdentifier()
	{
		var compilers = new[] { EngineCrossgen2(), StockCrossgen2() }.Where( c => c is not null ).ToArray();
		if ( compilers.Length == 0 )
			Assert.Inconclusive( "No crossgen2 on this machine: restore the runtime build's with a Windows Retail build" );

		var identifiers = new List<string>();
		for ( var i = 0; i < compilers.Length; i++ )
		{
			var identifier = ReadyToRunImages.CompilerIdentifier( Image( compilers[i] ) );
			StringAssert.StartsWith( identifier, "Crossgen2 " );
			Assert.AreEqual( ReadyToRunImages.IdentifierOf( compilers[i] ), identifier, compilers[i] );
			identifiers.Add( identifier );
		}

		if ( compilers.Length == 2 )
			Assert.AreNotEqual( identifiers[0], identifiers[1], "The runtime build's crossgen2 and the SDK's write the same identifier" );
		else
			Assert.Inconclusive( $"Only {compilers[0]} is on this machine, so only its identifier was read" );
	}

	/// <summary>
	/// What a Retail build checks after it compiles: the runtime build's crossgen2's images pass, the SDK's are refused, and so
	/// is any crossgen2 of another runtime commit than the runtime's.
	/// </summary>
	[TestMethod]
	public void Verify_AcceptsOnlyTheRuntimeBuildsCompiler()
	{
		var engine = EngineCrossgen2();
		var stock = StockCrossgen2();
		if ( engine is null || stock is null )
			Assert.Inconclusive( "Needs both the runtime build's crossgen2 (engine/Tools/thirdparty) and the SDK's (NuGet cache)" );

		var crossgen2Dir = Path.GetDirectoryName( Path.GetDirectoryName( engine ) );
		var ilDir = Path.GetDirectoryName( Il.Value );

		var dotnetDir = Directory.CreateDirectory( Path.Combine( root, "dotnet" ) ).FullName;
		File.WriteAllLines( Path.Combine( dotnetDir, "sbox-runtime.txt" ), ["dotnet/runtime", $"commit {ReadyToRunImages.CommitOf( engine )}"] );

		var good = Path.GetDirectoryName( Image( engine ) );
		var problems = ReadyToRunImages.Verify( good, ilDir, crossgen2Dir, dotnetDir );
		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );

		var bad = Path.GetDirectoryName( Image( stock ) );
		problems = ReadyToRunImages.Verify( bad, ilDir, crossgen2Dir, dotnetDir );
		Assert.AreEqual( 1, problems.Count, string.Join( "\n", problems ) );
		StringAssert.Contains( problems[0], ReadyToRunImages.IdentifierOf( stock ) );

		File.WriteAllLines( Path.Combine( dotnetDir, "sbox-runtime.txt" ), ["dotnet/runtime", "commit 0000000000000000000000000000000000000000"] );
		problems = ReadyToRunImages.Verify( good, ilDir, crossgen2Dir, dotnetDir );
		Assert.AreEqual( 1, problems.Count, string.Join( "\n", problems ) );
		StringAssert.Contains( problems[0], "is a build of" );
	}
}
