using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Sandbox.Generator;
using System.IO;

namespace CompilingTests;

/// <summary>Compile generated callbacks, including declarations that the launcher itself doesn't use.</summary>
[TestClass]
public class PanelEventGeneratorTests
{
	const string Contracts = """
		namespace Sandbox.UI
		{
			[System.AttributeUsage(System.AttributeTargets.Method)]
			public sealed class PanelEventAttribute : System.Attribute
			{
				public string Name { get; set; }
				public PanelEventAttribute(string name = null) { Name = name; }
			}
			public class PanelEvent
			{
				public object Value { get; set; }
				public void StopPropagation() { }
			}
			public class Panel
			{
				protected virtual void InitializeCompiledEvents() { }
				protected void AddAutomaticEventListener(string name, System.Action<PanelEvent> callback) { }
			}
		}
		""";

	static readonly MetadataReference[] References =
	[
		MetadataReference.CreateFromFile( typeof( object ).Assembly.Location ),
		MetadataReference.CreateFromFile( Path.Combine( Path.GetDirectoryName( typeof( object ).Assembly.Location ), "System.Runtime.dll" ) ),
		MetadataReference.CreateFromFile( Path.Combine( Path.GetDirectoryName( typeof( object ).Assembly.Location ), "System.ComponentModel.Primitives.dll" ) )
	];

	sealed class Options( bool enabled ) : AnalyzerConfigOptions
	{
		public override bool TryGetValue( string key, out string value )
		{
			value = enabled ? "true" : "false";
			return key == "build_property.SandboxCompiledUI";
		}
	}
	sealed class Config( bool enabled ) : AnalyzerConfigOptionsProvider
	{
		public override AnalyzerConfigOptions GlobalOptions { get; } = new Options( enabled );
		public override AnalyzerConfigOptions GetOptions( SyntaxTree tree ) => GlobalOptions;
		public override AnalyzerConfigOptions GetOptions( AdditionalText textFile ) => GlobalOptions;
	}

	static (GeneratorDriverRunResult Result, Compilation Output) Generate( string source, bool enabled = true, MetadataReference externalBase = null )
	{
		var parse = new CSharpParseOptions( LanguageVersion.Preview );
		var trees = externalBase is null
			? new[] { CSharpSyntaxTree.ParseText( Contracts, parse ), CSharpSyntaxTree.ParseText( source, parse ) }
			: new[] { CSharpSyntaxTree.ParseText( source, parse ) };
		var references = externalBase is null ? References : References.Append( externalBase );
		var compilation = CSharpCompilation.Create( "PanelGeneratorTests", trees, references,
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );
		GeneratorDriver driver = CSharpGeneratorDriver.Create( [new PanelEventGenerator().AsSourceGenerator()], parseOptions: parse, optionsProvider: new Config( enabled ) );
		driver = driver.RunGeneratorsAndUpdateCompilation( compilation, out var output, out _ );
		return (driver.GetRunResult(), output);
	}

	static void AssertCompiles( Compilation compilation )
	{
		using var bytes = new MemoryStream();
		var emitted = compilation.Emit( bytes );
		Assert.IsTrue( emitted.Success, string.Join( "\n", emitted.Diagnostics ) );
	}

	[TestMethod]
	public void NormalGameCompilationDoesNotRequirePartialEventClasses()
	{
		var (result, output) = Generate( "class Ordinary : Sandbox.UI.Panel { [Sandbox.UI.PanelEvent] void Click() {} }", enabled: false );
		Assert.AreEqual( 0, result.Diagnostics.Length );
		Assert.AreEqual( 0, result.GeneratedTrees.Length );
		AssertCompiles( output );
	}

	[TestMethod]
	[DataRow( "class MissingPartial : Sandbox.UI.Panel { [Sandbox.UI.PanelEvent] void Click() {} }" )]
	[DataRow( "file partial class FileLocal : Sandbox.UI.Panel { [Sandbox.UI.PanelEvent] void Click() {} }" )]
	[DataRow( "class Container { partial class Nested : Sandbox.UI.Panel { [Sandbox.UI.PanelEvent] void Click() {} } }" )]
	public void UnsupportedDeclarationsProduceGeneratorDiagnostics( string source )
	{
		var (result, _) = Generate( source );
		Assert.IsTrue( result.Diagnostics.Any( d => d.Id == "SBUI001" && d.Severity == DiagnosticSeverity.Error ) );
		Assert.IsFalse( result.Diagnostics.Any( d => d.Id == "CS8785" ), "The generator must diagnose the declaration, not crash." );
	}

	[TestMethod]
	[DataRow( "void Click<T>(T value) {}" )]
	[DataRow( "void Click(ref int value) {}" )]
	[DataRow( "void Click(int a, int b) {}" )]
	[DataRow( "System.ReadOnlySpan<int> Click() => default;" )]
	public void UnsupportedSignaturesFailBeforeInvalidCallbacksAreEmitted( string method )
	{
		var (result, output) = Generate( "partial class Invalid : Sandbox.UI.Panel { [Sandbox.UI.PanelEvent] " + method + " }" );
		Assert.IsTrue( result.Diagnostics.Any( d => d.Id == "SBUI001" ) );
		AssertCompiles( output );
	}

	[TestMethod]
	public void ExplicitInterfaceHandlersAreNotSilentlyDropped()
	{
		var (result, _) = Generate( "interface IClick { void Click(); } partial class Invalid : Sandbox.UI.Panel, IClick { [Sandbox.UI.PanelEvent] void IClick.Click() {} }" );
		Assert.IsTrue( result.Diagnostics.Any( d => d.Id == "SBUI001" && d.GetMessage().Contains( "explicit interface" ) ) );
	}

	[TestMethod]
	public void GenericNestedClassesAndAttributedOverridesCompile()
	{
		var (result, output) = Generate( """
			public partial class Outer<T> where T : struct
			{
				public partial class Base : Sandbox.UI.Panel
				{
					[Sandbox.UI.PanelEvent("first")] protected virtual bool Click(T value) => true;
				}
				public partial class Derived : Base
				{
					[Sandbox.UI.PanelEvent(Name="second")] protected override bool Click(T value) => false;
				}
			}
			""" );
		Assert.AreEqual( 0, result.Diagnostics.Length, string.Join( "\n", result.Diagnostics ) );
		AssertCompiles( output );
	}

	[TestMethod]
	[DataRow( "protected", false )]
	[DataRow( "internal", true )]
	public void CrossAssemblyHandlerAccessibilityIsChecked( string visibility, bool expectError )
	{
		var generatedParent = Generate( $"public partial class Parent : Sandbox.UI.Panel {{ [Sandbox.UI.PanelEvent] {visibility} void Click() {{}} }}" );
		Assert.AreEqual( 0, generatedParent.Result.Diagnostics.Length );
		var parent = generatedParent.Output.WithAssemblyName( "PanelParent" );
		using var image = new MemoryStream();
		var emitted = parent.Emit( image );
		Assert.IsTrue( emitted.Success, string.Join( "\n", emitted.Diagnostics ) );
		var (result, output) = Generate( "public partial class Child : Parent {}", externalBase: MetadataReference.CreateFromImage( image.ToArray() ) );
		Assert.AreEqual( expectError, result.Diagnostics.Any( d => d.Id == "SBUI001" ) );
		AssertCompiles( output );
	}

	[TestMethod]
	public void ExternalBaseWithoutGeneratedDispatchersIsDiagnosed()
	{
		var parent = Generate( "public class Parent : Sandbox.UI.Panel { [Sandbox.UI.PanelEvent] protected void Click() {} }", enabled: false ).Output.WithAssemblyName( "PanelParent" );
		using var image = new MemoryStream();
		Assert.IsTrue( parent.Emit( image ).Success );
		var (result, output) = Generate( "public partial class Child : Parent {}", externalBase: MetadataReference.CreateFromImage( image.ToArray() ) );
		Assert.IsTrue( result.Diagnostics.Any( d => d.Id == "SBUI001" && d.GetMessage().Contains( "CompiledUI.Targets" ) ) );
		AssertCompiles( output );
	}

	[TestMethod]
	public void UnrelatedDeclarationsDoNotRenameGeneratedFiles()
	{
		const string source = "partial class Stable : Sandbox.UI.Panel { [Sandbox.UI.PanelEvent] void Click() {} }";
		var first = Generate( source ).Result.GeneratedTrees.Single();
		var second = Generate( "class Unrelated {} " + source ).Result.GeneratedTrees.Single();
		Assert.AreEqual( first.FilePath, second.FilePath );
		Assert.AreEqual( first.ToString(), second.ToString() );
	}
}
