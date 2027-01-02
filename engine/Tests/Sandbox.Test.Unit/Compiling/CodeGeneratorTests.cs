using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Generator;
using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CompilingTests;

/// <summary>
/// Exercises the public source-generation pipeline, including reparsing and emitting its returned text.
/// </summary>
[TestClass, DoNotParallelize]
public class CodeGeneratorTests
{
	private static readonly MetadataReference[] References =
	[
		MetadataReference.CreateFromFile( typeof( object ).Assembly.Location ),
		MetadataReference.CreateFromFile( Path.Combine( Path.GetDirectoryName( typeof( object ).Assembly.Location ), "System.Runtime.dll" ) ),
		MetadataReference.CreateFromFile( typeof( Component ).Assembly.Location ),
		MetadataReference.CreateFromFile( typeof( RenderAttributes ).Assembly.Location ),
		MetadataReference.CreateFromFile( typeof( Sandbox.UI.Panel ).Assembly.Location ),
		MetadataReference.CreateFromFile( typeof( ConCmdAttribute ).Assembly.Location ),
		MetadataReference.CreateFromFile( typeof( Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder ).Assembly.Location )
	];

	private static CodeGenerator CreateGenerator()
	{
		var generator = new CodeGenerator
		{
			AssemblyName = "CodeGeneratorTests",
			RootNamespace = "Example",
			GlobalUsings = ["System", "Sandbox", "Sandbox.UI", "Microsoft.AspNetCore.Components"]
		};
		foreach ( var reference in References )
		{
			generator.AddReference( reference );
		}

		return generator;
	}

	private static byte[] Emit( CodeGenerator.Result result )
	{
		Assert.IsTrue( result.Success, string.Join( "\n", result.Diagnostics ) );
		var trees = result.Files.Select( file => CSharpSyntaxTree.ParseText( file.Text, path: file.Path, encoding: Encoding.UTF8 ) );
		var compilation = CSharpCompilation.Create( "GeneratedTests", trees, References,
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );
		using var stream = new MemoryStream();
		var emitted = compilation.Emit( stream );
		Assert.IsTrue( emitted.Success, string.Join( "\n", emitted.Diagnostics ) );
		return stream.ToArray();
	}

	/// <summary>
	/// Both profiles fold string-token literals even inside an ordinary call.
	/// </summary>
	[TestMethod]
	[DataRow( CodeGenProfile.CSharp )]
	[DataRow( CodeGenProfile.Script )]
	public async Task NestedTokenCallPreservesValue( CodeGenProfile profile )
	{
		var generator = CreateGenerator();
		generator.Profile = profile;
		generator.AddFile( "Probe.cs", """
			public static class Probe
			{
				static uint Token( StringToken value ) => value.Value;
				static uint Identity( uint value ) => value;
				public static uint Run() => Identity( Token( "ui.click" ) );
				public static uint Unicode() => Identity( Token( "Épaule_左腕" ) );
			}
			""" );

		var result = await generator.GenerateAsync();
		var text = result.Files.Single( x => x.Path == "Probe.cs" ).Text;
		StringAssert.Contains( text, "StringToken.Literal" );
		var assembly = Assembly.Load( Emit( result ) );
		Assert.AreEqual( new StringToken( "ui.click" ).Value, assembly.GetType( "Probe" ).GetMethod( "Run" ).Invoke( null, null ) );
		Assert.AreEqual( new StringToken( "Épaule_左腕" ).Value, assembly.GetType( "Probe" ).GetMethod( "Unicode" ).Invoke( null, null ) );
	}

	[TestMethod]
	[DataRow( CodeGenProfile.CSharp )]
	[DataRow( CodeGenProfile.Script )]
	public async Task BoneLiteralsSelectTokenOverloadsIncludingNamedArguments( CodeGenProfile profile )
	{
		var generator = CreateGenerator();
		generator.Profile = profile;
		const string source = """
			public static class Probe
			{
				public static void Run( SkinnedModelRenderer renderer, SceneModel sceneModel, Model model )
				{
					renderer.TryGetBoneTransform( tx: out var world, boneName: "hand_R" );
					renderer.TryGetBoneTransformLocal( "hand_R", out var local );
					renderer.TryGetBoneTransformAnimation( "hand_R", out var animation );
					renderer.GetBoneObject( "hand_R" );
					model.Bones.GetBone( "hand_R" );
					model.Bones.HasBone( "hand_R" );
					model.Bones.GetBone( "ÉPAULE" );
					model.GetBoneTransform( "hand_R" );
					sceneModel.GetBoneWorldTransform( "hand_R" );
					sceneModel.GetBoneLocalTransform( "hand_R" );
				}
			}
			""";

		// The IDE binds the original calls before the engine folds literals to tokens.
		var tree = CSharpSyntaxTree.ParseText( "using Sandbox;\n" + source );
		var compilation = CSharpCompilation.Create( "BoneCalls", [tree], References,
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );
		var diagnostics = compilation.GetDiagnostics().Where( d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS0618" ).ToArray();
		Assert.AreEqual( 0, diagnostics.Length, string.Join( "\n", diagnostics.Select( d => d.ToString() ) ) );

		generator.AddFile( "Probe.cs", source );

		var result = await generator.GenerateAsync();
		var text = result.Files.Single( x => x.Path == "Probe.cs" ).Text;
		Assert.AreEqual( 10, text.Split( "global::Sandbox.StringToken.Literal" ).Length - 1 );
		Emit( result );
	}

	/// <summary>
	/// Only compiled addons resolve cloud providers and diagnose nonliteral asset names.
	/// </summary>
	[TestMethod]
	[DataRow( CodeGenProfile.CSharp )]
	[DataRow( CodeGenProfile.Script )]
	public void OnlyCSharpResolvesCloudProviders( CodeGenProfile profile )
	{
		const string providers = """
			public sealed class CloudAssetProviderAttribute : System.Attribute { }
			public static class External
			{
				[CloudAssetProvider] public static string Fetch( string name ) => name;
			}
			""";
		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary );
		var dependency = CSharpCompilation.Create( "Providers", [CSharpSyntaxTree.ParseText( providers )], References, options );
		using var image = new MemoryStream();
		Assert.IsTrue( dependency.Emit( image ).Success );
		var refs = References.Append( MetadataReference.CreateFromImage( image.ToArray() ) );

		const string calls = """
			using static External;
			using Marker = CloudAssetProviderAttribute;
			public class Probe
			{
				[Marker] public string Local( string name ) => name;
				public void Run( Probe other, string name )
				{
					Fetch( "org.external" );
					Fetch( name );
					other?.Local( name );
					Sandbox.Cloud.Model( name );
				}
			}
			""";
		var compiler = CSharpCompilation.Create( "Consumer", [CSharpSyntaxTree.ParseText( calls, path: "Probe.cs" )], refs, options );
		int resolved = 0;
		var processor = new Processor
		{
			Profile = profile,
			PackageAssetResolver = _ =>
			{
				Interlocked.Increment( ref resolved );
				return "assets/model.vmdl";
			}
		};
		processor.Run( compiler );

		Assert.IsNull( processor.Exception );
		var dependencies = processor.Compilation.SyntaxTrees.SingleOrDefault( tree => tree.FilePath == "_gen__AddedCode.cs" );
		if ( profile == CodeGenProfile.Script )
		{
			Assert.AreEqual( 0, resolved );
			Assert.IsFalse( processor.Diagnostics.Any() );
			Assert.IsNull( dependencies );
			return;
		}

		Assert.AreEqual( 1, resolved );
		Assert.AreEqual( 3, processor.Diagnostics.Count( x => x.GetMessage() == "Must use a string literal for a CloudAssetProvider" ) );
		Assert.IsNotNull( dependencies );
		StringAssert.Contains( dependencies.ToString(), "org.external" );
	}

	[TestMethod]
	public async Task LineBreaksInSummariesParse()
	{
		var generator = CreateGenerator();
		generator.AddFile( "Docs.cs", """
			/// <summary>
			/// One<br/><b>two</b>
			/// </summary>
			public class Docs { }
			""" );

		var result = await generator.GenerateAsync();
		var description = Assembly.Load( Emit( result ) ).GetType( "Docs" ).GetCustomAttribute<DescriptionAttribute>().Value;
		Assert.AreEqual( "One<br/><b>two</b>", description );
		Assert.AreEqual( 3, Sandbox.Html.INode.Parse( description ).Children.Count() );
	}

	/// <summary>
	/// Breen supplies plain summaries while codegen retains parameter and return descriptions.
	/// </summary>
	[TestMethod]
	public async Task ScriptProfileKeepsParameterAndReturnDescriptions()
	{
		var generator = CreateGenerator();
		generator.Profile = CodeGenProfile.Script;
		generator.AddFile( "Docs.csx", """
			/// <summary>
			/// Plain summary.
			/// </summary>
			public class Docs
			{
				/// <param name="value">Authored parameter.</param>
				/// <returns>Authored return.</returns>
				public int Read( int value ) => value;
			}
			""" );

		var result = await generator.GenerateAsync();
		var type = Assembly.Load( Emit( result ) ).GetType( "Docs" );
		Assert.IsFalse( type.IsDefined( typeof( DescriptionAttribute ), false ) );
		var method = type.GetMethod( "Read" );
		Assert.AreEqual( "Authored parameter.", method.GetParameters()[0].GetCustomAttribute<DescriptionAttribute>().Value );
		Assert.AreEqual( "Authored return.", method.ReturnParameter.GetCustomAttribute<DescriptionAttribute>().Value );
	}

	/// <summary>
	/// Wrapped getters keep throw and cast expressions valid in the compiler tree and the generated source.
	/// </summary>
	[TestMethod]
	[DataRow( CodeGenProfile.CSharp )]
	[DataRow( CodeGenProfile.Script )]
	public async Task GeneratesExpressionBodiedSyncGetters( CodeGenProfile profile )
	{
		var generator = CreateGenerator();
		generator.Profile = profile;
		generator.AddFile( "Tool.cs", """
			public class Tool : Component
			{
				object saved;
				[Sync] public string Label { get => saved as string; set => saved = value; }
				[Sync] public int Value { get => throw new Exception( "getter offline" ); set {} }
			}
			""" );

		Emit( await generator.GenerateAsync() );
	}

	/// <summary>
	/// Resolves cross-file attributes and bases, generating the existing Sync and RPC contracts.
	/// </summary>
	[TestMethod]
	public async Task GeneratesNetworkingAcrossCsAndCsxFiles()
	{
		var generator = CreateGenerator();
		generator.AddFile( "Base.cs", "public class ProbeBase : Component { }" );
		generator.AddFile( "Probe.csx", """
			public class Probe : ProbeBase
			{
				[Sync] public int Value { get; set; }
				[Rpc.Host] public void SetValue( int value ) { Value = value; }
			}
			""" );

		var result = await generator.GenerateAsync();
		Emit( result );
		var probe = result.Files.Single( x => x.Path == "Probe.csx" );
		Assert.AreEqual( "Probe.csx", probe.SourcePath );
		StringAssert.Contains( probe.Text, "__sync_SetValue" );
		StringAssert.Contains( probe.Text, "__sync_GetValue" );
		StringAssert.Contains( probe.Text, "__rpc_Wrapper" );
	}

	/// <summary>
	/// Script enums keep their documentation as comments: the script compiler accepts no attributes
	/// on enums or their members. Compiled enums and script classes still receive descriptions.
	/// </summary>
	[TestMethod]
	public async Task ScriptEnumsDoNotReceiveDescriptionAttributes()
	{
		const string source = """
			/// <summary>
			/// How values combine.
			/// </summary>
			public enum {0}
			{
				/// <summary>
				/// Adds them.
				/// </summary>
				Add,
				Subtract
			}
			""";
		var generator = CreateGenerator();
		generator.AddFile( "Compiled.cs", source.Replace( "{0}", "CompiledMode" ) );
		generator.AddFile( "Probe.csx", source.Replace( "{0}", "ScriptMode" ) + """

			/// <summary>
			/// A documented script class.
			/// </summary>
			public class Probe : Component
			{
				[Sync] public ScriptMode Mode { get; set; }
			}
			""" );

		var result = await generator.GenerateAsync();
		Emit( result );

		var compiled = result.Files.Single( x => x.Path == "Compiled.cs" ).Text;
		StringAssert.Contains( compiled, "DescriptionAttribute( \"How values combine.\" )" );
		StringAssert.Contains( compiled, "DescriptionAttribute( \"Adds them.\" )" );

		var script = result.Files.Single( x => x.Path == "Probe.csx" ).Text;
		Assert.IsFalse( script.Contains( "How values combine.\" )" ), script );
		Assert.IsFalse( script.Contains( "Adds them.\" )" ), script );
		StringAssert.Contains( script, "/// How values combine." );
		StringAssert.Contains( script, "DescriptionAttribute( \"A documented script class.\" )" );
	}

	/// <summary>
	/// Generated wrappers remain executable after source is serialized and parsed again.
	/// </summary>
	[TestMethod]
	public async Task ReturnedSourceExecutesExistingCodegenWrappers()
	{
		var generator = CreateGenerator();
		generator.AddFile( "Wrapper.cs", """
			[CodeGenerator( CodeGeneratorFlags.Instance | CodeGeneratorFlags.WrapMethod, "Wrap" )]
			public class CountAttribute : Attribute { }
			public class Counter
			{
				public int Calls;
				public int Value;
				[Count] public void SetValue( int value ) { Value = value; }
				void Wrap( WrappedMethod method, int value )
				{
					Calls++;
					method.Resume();
				}
			}
			""" );

		var result = await generator.GenerateAsync();
		var assembly = Assembly.Load( Emit( result ) );
		var type = assembly.GetType( "Counter" );
		var instance = Activator.CreateInstance( type );
		type.GetMethod( "SetValue" ).Invoke( instance, [42] );
		Assert.AreEqual( 42, type.GetField( "Value" ).GetValue( instance ) );
		Assert.AreEqual( 1, type.GetField( "Calls" ).GetValue( instance ) );
	}

	/// <summary>
	/// Razor panels retain namespaces, callbacks, C# dependencies and source mappings.
	/// </summary>
	[TestMethod]
	public async Task GeneratesRazorWithSharedCode()
	{
		var generator = CreateGenerator();
		generator.AddFile( "Shared.cs", "public static class Shared { public static string Title => \"Hello\"; }" );
		generator.AddFile( "UI/Counter.razor", """
			@using Sandbox.UI
			@inherits Panel
			<root>
				<label>@Shared.Title</label>
				@for ( var i = 0; i < 3; i++ )
				{
					<label>@i</label>
				}
				<button onclick=@Increment>Count: @count</button>
			</root>
			@code {
				int count;
				void Increment() { count++; }
			}
			""" );

		var result = await generator.GenerateAsync();
		Emit( result );
		var panel = result.Files.Single( x => x.SourcePath == "UI/Counter.razor" );
		StringAssert.Contains( panel.Text, "namespace Example.UI" );
		StringAssert.Contains( panel.Text, "BuildRenderTree" );
		StringAssert.Contains( panel.Text, "UI/Counter.razor" );
	}

	/// <summary>
	/// Repeated generation uses original inputs and snapshots changes made after a call starts.
	/// </summary>
	[TestMethod]
	public async Task UpdatesInputsWithoutRegeneratingGeneratedCode()
	{
		var generator = CreateGenerator();
		generator.Defines = ["FIRST"];
		generator.AddFile( @"./Components\Probe.csx", """
			public class Probe : Component
			{
				#if FIRST
				[Sync] public int First { get; set; }
				#else
				[Sync] public int Second { get; set; }
				#endif
			}
			""" );
		var firstTask = generator.GenerateAsync();
		generator.Defines[0] = "SECOND";
		var first = await firstTask;
		var firstAssembly = Assembly.Load( Emit( first ) );
		Assert.IsNotNull( firstAssembly.GetType( "Probe" ).GetProperty( "First" ) );
		Assert.IsNull( firstAssembly.GetType( "Probe" ).GetProperty( "Second" ) );
		StringAssert.Contains( first.Files.Single( x => x.SourcePath is not null ).Text, "__First_" );

		generator.AddFile( "Components/Probe.csx", "public class Probe : Component { [Sync] public int Second { get; set; } }" );
		var second = await generator.GenerateAsync();
		var repeated = await generator.GenerateAsync();
		Emit( second );
		CollectionAssert.AreEqual( second.Files.ToArray(), repeated.Files.ToArray() );
		Assert.IsTrue( generator.RemoveFile( @"Components\Probe.csx" ) );
		Assert.IsFalse( generator.RemoveFile( "Components/Probe.csx" ) );
		generator.AddFile( "First.cs", "public class First : Component { }" );
		generator.AddFile( "Second.cs", "public class Second : Component { }" );
		var pending = generator.GenerateAsync();
		generator.ClearFiles();
		Emit( await pending );
		Assert.IsFalse( (await generator.GenerateAsync()).Files.Any( x => x.SourcePath is not null ) );
		generator.AddFile( "Replacement.cs", "public class Replacement : Component { }" );
		Emit( await generator.GenerateAsync() );
	}

	/// <summary>
	/// Switching a normalized path between companion and output preserves the role captured by each generation.
	/// </summary>
	[TestMethod]
	public async Task SnapshotsCompanionRoleWhenReplacingFiles()
	{
		var generator = CreateGenerator();
		const string source = "public class Shared { }";
		generator.AddFile( "Probe.cs", "public class Probe : Shared { }" );
		generator.AddCompanionFile( @"./Types\Shared.cs", source );
		var companion = generator.GenerateAsync();

		generator.AddFile( "Types/Shared.cs", source );
		var target = generator.GenerateAsync();
		generator.AddCompanionFile( "Types/Shared.cs", source );

		var first = await companion;
		Assert.IsTrue( first.Success, string.Join( "\n", first.Diagnostics ) );
		Assert.IsFalse( first.Files.Any( file => file.SourcePath == "Types/Shared.cs" ) );
		Emit( await target );
		Assert.IsFalse( (await generator.GenerateAsync()).Files.Any( file => file.SourcePath == "Types/Shared.cs" ) );
	}

	/// <summary>
	/// A pre-parsed companion obeys each generation's defines and retains its authored error location.
	/// Replacing the same path with a target while a generation is in flight keeps the two inputs independent.
	/// </summary>
	[TestMethod]
	public async Task ParsedCompanionsFollowSnapshotOptionsAndMappedLocations()
	{
		const string source = "#line 51 \"workshop/original.csx\"\n#if BROKEN\n#error consumed wrong branch\n#endif\npublic class Shared { }";
		var generator = CreateGenerator();
		generator.Defines = [];
		generator.AddFile( "Probe.cs", "public class Probe : Shared { }" );
		var tree = CSharpSyntaxTree.ParseText( source, CSharpParseOptions.Default, "old-path.cs", Encoding.UTF8 );
		generator.AddCompanionTree( @"./Types\Shared.cs", tree );
		var good = generator.GenerateAsync();

		generator.Defines = ["BROKEN"];
		var bad = generator.GenerateAsync();
		generator.AddFile( "Types/Shared.cs", "public class Shared { }" );
		var replacement = generator.GenerateAsync();

		var compiled = await good;
		Assert.IsTrue( compiled.Success, string.Join( "\n", compiled.Diagnostics ) );
		Assert.IsFalse( compiled.Files.Any( f => f.SourcePath == "Types/Shared.cs" ) );

		var error = (await bad).Diagnostics.First( d => d.Id == "CS1029" );
		var line = error.Location.GetMappedLineSpan();
		Assert.AreEqual( "workshop/original.csx", line.Path );
		Assert.AreEqual( 52, line.StartLinePosition.Line + 1 );
		Emit( await replacement );
	}

	/// <summary>
	/// A script tree must be reparsed under the regular generator grammar, while Razor requires Razor source.
	/// </summary>
	[TestMethod]
	public async Task ParsedCompanionsKeepRegularDiagnostics()
	{
		var generator = CreateGenerator();
		const string source = "#r \"Missing.dll\"\npublic class Decl { }";
		var script = CSharpSyntaxTree.ParseText( source, CSharpParseOptions.Default.WithKind( SourceCodeKind.Script ), "other.csx" );
		Assert.ThrowsException<ArgumentException>( () => generator.AddCompanionTree( "Panel.razor", script ) );
		generator.AddCompanionTree( "Types.csx", script );
		var parsed = await generator.GenerateAsync();
		generator.AddCompanionFile( "Types.csx", source );
		var text = await generator.GenerateAsync();

		Assert.IsFalse( parsed.Success );
		CollectionAssert.AreEquivalent( text.Diagnostics.Select( d => d.ToString() ).ToArray(),
			parsed.Diagnostics.Select( d => d.ToString() ).ToArray() );
		Assert.IsTrue( generator.RemoveFile( "./Types.csx" ) );
		Assert.IsTrue( (await generator.GenerateAsync()).Success );
	}

	/// <summary>
	/// Invalid input produces diagnostics instead of successful, partially generated code.
	/// </summary>
	[TestMethod]
	[DataRow( "Bad.cs", "public class Broken {", "CS" )]
	[DataRow( "Bad.cs", "public class Broken { [Unknown] public int Value { get; set; } }", "CS" )]
	[DataRow( "Bad.cs", "public class Broken { [Sync] public int Value { get; set; } }", "SB" )]
	[DataRow( "Bad.csx", "return 42;", "SB6003" )]
	[DataRow( "Bad.razor", "@inherits Sandbox.UI.Panel\n<div>", "RZ" )]
	public async Task ReportsInputErrors( string path, string source, string diagnosticPrefix )
	{
		var generator = CreateGenerator();
		generator.AddFile( path, source );
		var result = await generator.GenerateAsync();
		Assert.IsFalse( result.Success );
		Assert.IsTrue( result.Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error
			&& x.Id.StartsWith( diagnosticPrefix ) && x.Location.GetMappedLineSpan().Path == path ), string.Join( "\n", result.Diagnostics ) );
	}

	/// <summary>
	/// Razor syntax and C# errors point at authored lines, including with inferred folder namespaces.
	/// </summary>
	[TestMethod]
	public async Task RazorDiagnosticsUseOriginalLines()
	{
		var generator = CreateGenerator();
		generator.AddFile( "UI/Broken.razor", "<div>\n@MissingValue\n</div>" );
		var result = await generator.GenerateAsync();
		var error = result.Diagnostics.Single( x => x.Id == "CS0103" );
		Assert.AreEqual( "UI/Broken.razor", error.Location.GetMappedLineSpan().Path );
		Assert.AreEqual( 1, error.Location.GetMappedLineSpan().StartLinePosition.Line );

		generator.AddFile( "UI/Broken.razor", "<div>\n<span>\n</div>" );
		result = await generator.GenerateAsync();
		Assert.IsTrue( result.Diagnostics.Any( x => x.Id.StartsWith( "RZ" )
			&& x.Location.GetLineSpan().StartLinePosition.Line == 1 ), string.Join( "\n", result.Diagnostics ) );
	}

	/// <summary>
	/// Cancellation and path validation do not consume or change the supplied files.
	/// </summary>
	[TestMethod]
	public async Task ValidatesPathsAndCancellation()
	{
		var generator = CreateGenerator();
		Assert.ThrowsException<ArgumentException>( () => generator.AddFile( "../Escape.cs", "" ) );
		Assert.ThrowsException<ArgumentException>( () => generator.AddFile( "C:/Absolute.cs", "" ) );
		Assert.ThrowsException<ArgumentException>( () => generator.AddFile( "Image.png", "" ) );
		generator.AddFile( "Valid.cs", "public class Valid { }" );
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		await Assert.ThrowsExceptionAsync<TaskCanceledException>( () => generator.GenerateAsync( cancellation.Token ) );
		Emit( await generator.GenerateAsync() );
	}
}
