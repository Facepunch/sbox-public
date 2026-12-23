using System;
using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;

namespace CompilingTests;

[TestClass]
[DoNotParallelize]
public partial class CodeArchiveTest
{
	static void AreEqual( CodeArchive a, CodeArchive b )
	{
		Assert.AreEqual( a.Configuration.RootNamespace, b.Configuration.RootNamespace );
		Assert.AreEqual( a.Configuration.DefineConstants, b.Configuration.DefineConstants );
		Assert.AreEqual( a.Configuration.NoWarn, b.Configuration.NoWarn );
		Assert.AreEqual( a.Configuration.WarningsAsErrors, b.Configuration.WarningsAsErrors );
		Assert.AreEqual( a.Configuration.Nullables, b.Configuration.Nullables );
		Assert.AreEqual( a.Configuration.ReleaseMode, b.Configuration.ReleaseMode );
		Assert.AreEqual( a.Configuration.Whitelist, b.Configuration.Whitelist );
		Assert.AreEqual( a.Configuration.Unsafe, b.Configuration.Unsafe );
		Assert.AreEqual( a.References.Count(), b.References.Count() );
		Assert.AreEqual( a.SyntaxTrees.Count(), b.SyntaxTrees.Count() );
	}

	static async Task<CompilerOutput> CompileAndTest( CodeArchive a, Compiler.Configuration? hostConfiguration = null )
	{
		using var group = new CompileGroup( "Test" );
		var compiler = group.GetOrCreateCompiler( "test" );
		if ( hostConfiguration is { } configuration ) compiler.SetConfiguration( configuration );

		compiler.UpdateFromArchive( a );

		await group.BuildAsync();

		return compiler.Output;
	}

	[TestMethod]
	public async Task DisposingGroupReleasesCompilersAndBuildResults()
	{
		var group = new CompileGroup( "Test" );
		var first = group.GetOrCreateCompiler( "first" );
		var second = group.GetOrCreateCompiler( "second" );
		var archive = new CodeArchive { CompilerName = "first", Configuration = new Compiler.Configuration() };
		archive.References.Add( "Sandbox.Engine" );
		archive.References.Add( "Sandbox.System" );
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( "public class Example { }", path: "Example.cs" ) );
		first.UpdateFromArchive( new CodeArchive( archive.Serialize() ) );
		await group.BuildAsync();
		Assert.IsTrue( group.BuildResult.Success, group.BuildResult.BuildDiagnosticsString() );
		Assert.AreEqual( 1, group.BuildResult.Output.Count );

		group.Dispose();

		Assert.IsNull( first.Group );
		Assert.IsNull( second.Group );
		Assert.IsNull( group.BuildResult.Output );
	}

	/// <summary>
	/// Servers send archives, so how much one unpacks to is limited.
	/// </summary>
	[TestMethod]
	public void ArchiveThatUnpacksToTooMuchIsRefused()
	{
		var archive = new CodeArchive { CompilerName = "test", Configuration = new Compiler.Configuration() };
		archive.AdditionalFiles.Add( new( new string( ' ', 1024 * 1024 ), "Big.razor" ) );
		var bytes = archive.Serialize();

		var size = new CodeArchive( bytes ).UnpackedSize;
		Assert.IsTrue( size > 1024 * 1024 );
		Assert.AreEqual( size, new CodeArchive( bytes, size ).UnpackedSize );
		Assert.ThrowsException<System.IO.InvalidDataException>( () => new CodeArchive( bytes, size - 1 ) );
	}

	/// <summary>
	/// A Razor markup error fails the build with a Razor diagnostic on the .razor file,
	/// instead of feeding broken generated code to the code generator.
	/// </summary>
	[TestMethod]
	public async Task RazorMarkupErrorIsReportedOnRazorFile()
	{
		var archive = LegacyPanelArchive();
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( "public class Other { }", path: "Other.cs" ) );
		archive.AdditionalFiles.Add( new( """
			@using Sandbox.UI
			@inherits Panel
			<root>
				<div class="indicator"><</div>
			</root>
			""", "Indicator.razor" ) );

		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );

		Assert.IsFalse( output.Successful );
		Assert.IsTrue( output.Diagnostics.Any( x => x.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error
			&& x.Id.StartsWith( "RZ" ) && x.Location.GetLineSpan().Path == "Indicator.razor"
			&& x.Location.GetLineSpan().StartLinePosition.Line == 3 ), string.Join( "\n", output.Diagnostics ) );
	}

	/// <summary>
	/// Razor recovers from an unclosed tag, so panels that already build with one keep building.
	/// </summary>
	[TestMethod]
	public async Task RazorUnclosedTagStillCompiles()
	{
		var archive = LegacyPanelArchive();
		// Game projects generate this using, the AddAttribute extensions Razor calls are in that namespace
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( "global using Microsoft.AspNetCore.Components;", path: "Usings.cs" ) );
		archive.AdditionalFiles.Add( new( """
			@using Sandbox.UI
			@inherits Panel
			<root>
				<div class="indicator"><label>Hello</label>
			</root>
			""", "Unclosed.razor" ) );

		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );

		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
	}

	/// <summary>
	/// Nullable annotations in a .razor file follow the project's nullable setting, like they do in a .cs file.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public async Task RazorNullableAnnotationsFollowProjectSetting( bool nullables )
	{
		var archive = LegacyPanelArchive();
		archive.Configuration = new Compiler.Configuration { Nullables = nullables };
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( "global using Microsoft.AspNetCore.Components;", path: "Usings.cs" ) );
		archive.AdditionalFiles.Add( new( """
			@using System
			@using Sandbox.UI
			@inherits Panel
			<root>
				<div class="button" @onclick=@(() => OnKeyPressed( "1" ))>1</div>
			</root>
			@code {
				public Action<string>? KeyPressed { get; set; }

				void OnKeyPressed( string value ) => KeyPressed?.Invoke( value );
			}
			""", "Keypad.razor" ) );

		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );

		var diagnostics = string.Join( "\n", output.Diagnostics );
		Assert.IsTrue( output.Successful, diagnostics );

		// CS8669: nullable annotation used in generated code without a nullable context
		Assert.AreEqual( !nullables, output.Diagnostics.Any( x => x.Id == "CS8669" ), diagnostics );
	}

	[TestMethod]
	public async Task LegacyEngineArchiveResolvesForwardedGraphicsTypes()
	{
		var archive = new CodeArchive { CompilerName = "test", Configuration = new Compiler.Configuration() };
		archive.References.Add( "Sandbox.Engine" );
		archive.References.Add( "Sandbox.System" );
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			public static class GraphicsProbe
			{
				public static Sandbox.ImageFormat Format => Sandbox.ImageFormat.RGBA8888;
				public static Sandbox.BlendMode Blend => Sandbox.BlendMode.Normal;
			}
			""", path: "GraphicsProbe.cs" ) );

		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
		Assert.IsFalse( archive.References.Contains( "Sandbox.Graphics" ) );
	}

	[TestMethod]
	public async Task LegacyToolsArchiveResolvesForwardedDesktopAndProjectTypes()
	{
		var archive = new CodeArchive { CompilerName = "test", Configuration = new Compiler.Configuration { Whitelist = false } };
		archive.References.Add( "Sandbox.Engine" );
		archive.References.Add( "Sandbox.Tools" );
		archive.References.Add( "Sandbox.System" );
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			public static class WindowProbe
			{
				public static Sandbox.UI.RootPanel Root( Editor.PanelWindow window ) => window.Root;
				public static Sandbox.DataModel.ProjectConfig Configuration() => new() { Title = "Example" };
			}
			""", path: "WindowProbe.cs" ) );

		// Trust belongs to the editor host, not to the received archive's requested settings.
		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ), new Compiler.Configuration { Whitelist = false } );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
		Assert.IsFalse( archive.References.Contains( "Sandbox.Desktop" ) );
		Assert.IsFalse( archive.References.Contains( "Sandbox.Projects" ) );
	}

	/// <summary>
	/// As simple as things could be. Create a compile group with a single compiler.
	/// </summary>
	[TestMethod]
	public async Task SingleCompiler()
	{
		// Compile some shit
		var codePath = System.IO.Path.GetFullPath( "Data/code/base" );
		using var group = new CompileGroup( "Test" );
		var compiler = group.CreateCompiler( "test", codePath, new Compiler.Configuration() );
		await group.BuildAsync();

		// make sure it compiled right
		var o = compiler.Output;
		Assert.IsNotNull( o );
		Assert.IsNotNull( o.Compiler );
		Assert.IsNotNull( o.AssemblyData );
		Assert.IsNotNull( o.XmlDocumentation );
		Assert.IsNotNull( o.Diagnostics );
		Assert.IsNull( o.Exception );

		// make sure the archive got created right
		Assert.IsNotNull( o.Archive );
		Assert.IsNotNull( o.Archive.SyntaxTrees );
		Assert.AreNotEqual( 0, o.Archive.SyntaxTrees.Count() );
		Assert.AreNotEqual( 0, o.Archive.FileMap.Count() );
		Assert.AreNotEqual( 0, o.Archive.References.Count() );
		Assert.IsTrue( o.Archive.References.Count() < 50, "Make sure framework references aren't finding their way into References!" );

		// convert the archive to bytes gzipped json, mostly
		var data = o.Archive.Serialize();
		Assert.IsNotNull( data );

		// create a new code archive using that data
		var a = new CodeArchive();
		a.Deserialize( data );

		AreEqual( a, o.Archive );
		CollectionAssert.AreEqual( data, a.Serialize() );
		Assert.IsTrue( a.SyntaxTrees.All( tree => !tree.FilePath.Contains( codePath ) ) );
		Assert.IsFalse( a.SyntaxTrees.Any( tree => tree.GetText().ToString().Contains( "\"CompileTime\"" ) ) );

		// compile this code archive
		var p = await CompileAndTest( a );

		// make sure result is identical(ish)
		Assert.AreEqual( o.Successful, p.Successful );
		var assembly = Assembly.Load( p.AssemblyData );
		Assert.AreEqual( p.Version, assembly.GetName().Version );
		Assert.IsTrue( assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Any( x => x.Key == "CompileTime" ) );
		Assert.AreEqual( o.XmlDocumentation, p.XmlDocumentation );
		Assert.AreEqual( o.Diagnostics.Count, p.Diagnostics.Count );

	}

	/// <summary>
	/// Compiling a published archive preserves its original assembly version.
	/// </summary>
	[TestMethod]
	public async Task PreservesPublishedAssemblyVersion()
	{
		var archive = new CodeArchive { CompilerName = "test", Configuration = new Compiler.Configuration() };
		archive.References.Add( "Sandbox.Engine" );
		archive.References.Add( "Sandbox.System" );
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( "[assembly: System.Reflection.AssemblyVersion(\"1.2.3.4\")]",
			path: Sandbox.Generator.Processor.CompilerExtraPath ) );

		var loaded = new CodeArchive( archive.Serialize() );
		var output = await CompileAndTest( loaded );
		Assert.IsTrue( output.Successful );
		Assert.AreEqual( new Version( 1, 2, 3, 4 ), Assembly.Load( output.AssemblyData ).GetName().Version );
	}

	/// <summary>
	/// Archiving before parsing preserves the same sources, options and order as an immediate compile.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ArchiveBeforeParsing( bool stripDisabled )
	{
		var first = new MemoryFileSystem();
		first.WriteAllText( "Shared.cs", "class Z {}" );
		first.WriteAllText( "Private.Server.cs", "class ServerOnly {}" );
		first.WriteAllText( "Panel.razor", "<div>café &amp; ☀</div>" );
		var second = new MemoryFileSystem();
		second.WriteAllText( "Shared.cs", "class A {}" );

		using var group = new CompileGroup( "Archive test" );
		var settings = new Compiler.Configuration { StripDisabledTextTrivia = stripDisabled };
		var compiler = group.CreateCompiler( "test", null, settings );
		compiler.UseAbsoluteSourcePaths = false;
		compiler.AddSourceLocation( first );
		compiler.AddSourceLocation( second );

		var eager = compiler.BuildArchive( parseImmediately: true );
		var deferred = compiler.BuildArchive( parseImmediately: false );
		var bytes = eager.Serialize();
		CollectionAssert.AreEqual( bytes, deferred.Serialize() );

		// Lazy parsing uses the source and compiler settings captured by the build.
		first.WriteAllText( "Shared.cs", "class Changed {}" );
		deferred.Configuration = new Compiler.Configuration { DefineConstants = "CHANGED" };
		var expected = eager.SyntaxTrees.Select( tree => (tree.FilePath, tree.GetText().ToString(), tree.Options) ).ToArray();
		var actual = deferred.SyntaxTrees.Select( tree => (tree.FilePath, tree.GetText().ToString(), tree.Options) ).ToArray();
		CollectionAssert.AreEqual( expected, actual );
		deferred.Configuration = settings;
		CollectionAssert.AreEqual( bytes, deferred.Serialize() );

		var loaded = new CodeArchive( bytes );
		CollectionAssert.AreEqual( bytes, loaded.Serialize() );
		var server = loaded.SyntaxTrees.Single( tree => tree.FilePath == "Private.Server.cs" ).GetText().ToString();
		StringAssert.Contains( server, "#if SERVER" );
		Assert.AreEqual( !stripDisabled, server.Contains( "ServerOnly" ) );

		// Once exposed, the editable tree list is the source of truth for subsequent serializations.
		deferred.SyntaxTrees.Clear();
		Assert.AreEqual( 0, new CodeArchive( deferred.Serialize() ).SyntaxTrees.Count );
	}

	/// <summary>
	/// Multiple source roots can contain the same relative filename. Both survive a deterministic round trip.
	/// </summary>
	[TestMethod]
	[DataRow( "Shared.cs" )]
	[DataRow( "shared.cs" )]
	public void DuplicateSourcePathsRoundTrip( string secondPath )
	{
		var archive = new CodeArchive { Configuration = new Compiler.Configuration() };
		foreach ( var name in new[] { "First", "Second" } )
		{
			var path = $"C:/build/{name}/Shared.cs";
			archive.FileMap[path] = name == "First" ? "Shared.cs" : secondPath;
			archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( $"class {name} {{}}", path: path ) );
			archive.AdditionalFiles.Add( new( "<div/>", $"{name}.razor" ) );
		}

		var bytes = archive.Serialize();
		archive.SyntaxTrees.Reverse();
		archive.AdditionalFiles.Reverse();
		CollectionAssert.AreEqual( bytes, archive.Serialize() );
		var copy = new CodeArchive( bytes );
		Assert.AreEqual( 2, copy.SyntaxTrees.Select( tree => tree.FilePath ).Distinct().Count() );
		CollectionAssert.AreEqual( bytes, copy.Serialize() );

		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( "class Old {}", path: "Old.cs" ) );
		Assert.IsTrue( archive.MatchesShippedSources( new CompilerOutput( null, bytes ) ) );
	}

	/// <summary>
	/// As simple as things could be. Create a compile group with a single compiler.
	/// </summary>
	[TestMethod]
	public async Task SingleCompilerWithServer()
	{
		var codePath = System.IO.Path.GetFullPath( "Data/code/base_with_server" );
		using var group = new CompileGroup( "TestServer" );

		var compilerSettings = new Compiler.Configuration();
		compilerSettings.StripDisabledTextTrivia = true;

		var compiler = group.CreateCompiler( "test", codePath, compilerSettings );
		await group.BuildAsync();

		// make sure it compiled right
		var o = compiler.Output;
		Assert.IsNotNull( o );
		Assert.IsNotNull( o.Archive );
		Assert.IsNotNull( o.Archive.SyntaxTrees );

		// Find all .Server.cs files in the syntax trees
		var serverFiles = o.Archive.SyntaxTrees
						  .Where( x => x.FilePath.EndsWith( ".Server.cs", StringComparison.OrdinalIgnoreCase ) )
						  .ToArray();

		// Make sure we found at least one server file
		Assert.IsTrue( serverFiles.Length > 0, "No .Server.cs files found in test data" );

		// Check each server file's contents in CLIENT build
		foreach ( var serverFile in serverFiles )
		{
			var text = serverFile.GetText().ToString().Trim();
			var lines = text.Split( new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries );

			// Should only have #if SERVER and #endif - no content
			Assert.AreEqual( 2, lines.Length, $"Client server file {serverFile.FilePath} should only contain #if SERVER and #endif" );
			Assert.AreEqual( "#if SERVER", lines[0].Trim(), $"Server file {serverFile.FilePath} should start with #if SERVER" );
			Assert.AreEqual( "#endif", lines[1].Trim(), $"Server file {serverFile.FilePath} should end with #endif" );
		}

		// Configure server build 
		var serverSettings = new Compiler.Configuration();
		serverSettings.ReplacementDirectives[".Server.cs"] = "SERVER";
		serverSettings.DefineConstants += ";SERVER";

		var serverCompiler = group.CreateCompiler( "test.server", codePath, serverSettings );
		await group.BuildAsync();

		// make sure server build compiled right
		var serverOutput = serverCompiler.Output;
		Assert.IsNotNull( serverOutput );
		Assert.IsTrue( serverOutput.Successful, "Server build should compile successfully" );

		// Check server build files - should contain actual code
		var serverBuildFiles = serverOutput.Archive.SyntaxTrees
							  .Where( x => x.FilePath.EndsWith( ".Server.cs", StringComparison.OrdinalIgnoreCase ) )
							  .ToArray();

		foreach ( var serverFile in serverBuildFiles )
		{
			var text = serverFile.GetText().ToString().Trim();
			var lines = text.Split( new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries );

			// Should have content between directives
			Assert.IsTrue( lines.Length >= 3, $"Server build file {serverFile.FilePath} should have content between directives" );
			Assert.AreEqual( "#if SERVER", lines[0].Trim(), $"Server file {serverFile.FilePath} should start with #if SERVER" );
			Assert.AreEqual( "#endif", lines[lines.Length - 1].Trim(), $"Server file {serverFile.FilePath} should end with #endif" );
		}

		Assert.AreEqual( serverFiles.Length, serverBuildFiles.Length,
			"Server build should have same number of .Server.cs files" );
	}

	/// <summary>
	/// <see cref="Compiler.UpdateFromArchive"/> needs to copy references from the archive, otherwise
	/// assemblies can be loaded in the wrong order when players join a host. This was causing deserialization
	/// errors, with old versions of assemblies being referenced by other currently loaded assemblies.
	/// </summary>
	[TestMethod]
	public void ReferencesCopied()
	{
		using var group = new CompileGroup( "Test" );

		// Create a compiler to depend on
		group.CreateCompiler( "dependency", System.IO.Path.GetFullPath( "Data/code/base" ), new Compiler.Configuration() );

		// Create dependent compiler
		var dependantCompiler = group.CreateCompiler( "dependant", System.IO.Path.GetFullPath( "Data/code/dependant" ), new Compiler.Configuration() );

		// We haven't referenced the dependency yet
		Assert.IsFalse( dependantCompiler.HasReference( "package.dependency", true ) );

		// Update from archive with a reference to it
		var archive = new CodeArchive();

		archive.References.Add( "package.dependency" );

		dependantCompiler.UpdateFromArchive( archive );

		// We should have a reference now
		Assert.IsTrue( dependantCompiler.HasReference( "package.dependency", true ) );
	}
}
