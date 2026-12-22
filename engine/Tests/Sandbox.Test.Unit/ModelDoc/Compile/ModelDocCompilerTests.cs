using System;
using System.Linq;
using Sandbox;
using Sandbox.ModelDoc.Compile;
using Sandbox.ModelDoc.Document;

namespace ModelDocCompilerTests;

/// <summary>
/// Managed-only tests for <see cref="ModelDocCompiler"/>. Every test injects a recording compile delegate,
/// so validation, upgrade, and diagnostic handling are exercised without touching native interop.
/// </summary>
[TestClass]
public class ModelDocCompilerTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";
	private const string ModelDoc29Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc29:version{3cec427c-1b0e-4d48-a90a-0436f33a6041} -->";

	private const string SourcePath = "models/test/compile_me.vmdl";

	private sealed class RecordingCompiler
	{
		public int Calls { get; private set; }
		public string LastPath { get; private set; }
		public string LastText { get; private set; }
		public bool Result { get; init; } = true;

		public ModelDocCompileFunction Function => Compile;

		private ModelDocCompileArtifact Compile( string path, string text )
		{
			Calls++;
			LastPath = path;
			LastText = text;
			return new ModelDocCompileArtifact { Success = Result };
		}
	}

	private static string ValidDocument( string header = Header ) => $$"""
		{{header}}
		{
			rootNode =
			{
				_class = "RootNode"
				children = [ ]
			}
		}
		""";

	[TestMethod]
	public void CompilesValidDocumentThroughInjectedDelegate()
	{
		var recorder = new RecordingCompiler();
		var document = ModelDocDocument.Parse( ValidDocument() );

		var result = ModelDocCompiler.Compile( document, SourcePath,
			new ModelDocCompileOptions { CompileFunction = recorder.Function } );

		Assert.IsTrue( result.Success, result.Message );
		Assert.AreEqual( 1, recorder.Calls );
		Assert.AreEqual( SourcePath, recorder.LastPath );
		Assert.AreEqual( recorder.LastText, result.SourceText );
		StringAssert.Contains( result.SourceText, "modeldoc30" );
	}

	[TestMethod]
	public void RejectsEmptySourcePathWithoutCompiling()
	{
		var recorder = new RecordingCompiler();
		var document = ModelDocDocument.Parse( ValidDocument() );

		var result = ModelDocCompiler.Compile( document, "  ",
			new ModelDocCompileOptions { CompileFunction = recorder.Function } );

		Assert.IsFalse( result.Success );
		Assert.AreEqual( 0, recorder.Calls );
		Assert.IsTrue( result.Diagnostics.Any( d => d.Code == "SourcePathMissing" ) );
	}

	[TestMethod]
	public void RejectsNonVmdlExtensionWithoutCompiling()
	{
		var recorder = new RecordingCompiler();
		var document = ModelDocDocument.Parse( ValidDocument() );

		var result = ModelDocCompiler.Compile( document, "models/test/compile_me.txt",
			new ModelDocCompileOptions { CompileFunction = recorder.Function } );

		Assert.IsFalse( result.Success );
		Assert.AreEqual( 0, recorder.Calls );
		Assert.IsTrue( result.Diagnostics.Any( d => d.Code == "SourcePathExtension" ) );
	}

	[TestMethod]
	public void RejectsErrorDiagnosticsWithoutCompiling()
	{
		var recorder = new RecordingCompiler();
		// A known class other than RootNode on the root produces a RootClassInvalid error.
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RenderMeshList"
					children = [ ]
				}
			}
			""" );

		Assert.IsTrue( document.Diagnostics.Any( d => d.Severity == ModelDocDiagnosticSeverity.Error ) );

		var result = ModelDocCompiler.Compile( document, SourcePath,
			new ModelDocCompileOptions { CompileFunction = recorder.Function } );

		Assert.IsFalse( result.Success );
		Assert.AreEqual( 0, recorder.Calls );
		Assert.IsTrue( result.Diagnostics.Any( d => d.Code == "RootClassInvalid" ) );
	}

	[TestMethod]
	public void WarningsDoNotBlockCompile()
	{
		var source = $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					children = [ ]
				}
				surprise_member = "kept"
			}
			""";

		var withoutStrict = new RecordingCompiler();
		var lenient = ModelDocCompiler.Compile( ModelDocDocument.Parse( source ), SourcePath,
			new ModelDocCompileOptions { CompileFunction = withoutStrict.Function } );

		Assert.IsTrue( lenient.Success, lenient.Message );
		Assert.AreEqual( 1, withoutStrict.Calls );
		Assert.IsTrue( lenient.Diagnostics.Any( d => d.Severity == ModelDocDiagnosticSeverity.Warning ) );
	}

	[TestMethod]
	public void SurfacesCompileFailureWithPathAndDiagnostic()
	{
		var recorder = new RecordingCompiler { Result = false };
		var document = ModelDocDocument.Parse( ValidDocument() );

		var result = ModelDocCompiler.Compile( document, SourcePath,
			new ModelDocCompileOptions { CompileFunction = recorder.Function } );

		Assert.IsFalse( result.Success );
		Assert.AreEqual( 1, recorder.Calls );
		StringAssert.Contains( result.Message, SourcePath );
		Assert.IsTrue( result.Diagnostics.Any( d => d.Code == "CompileFailed" ) );
	}

	[TestMethod]
	public void CompilesUpgradedLegacySource()
	{
		var recorder = new RecordingCompiler();

		var result = ModelDocCompiler.Compile( ModelDocDocument.Parse( ValidDocument( ModelDoc29Header ) ), SourcePath,
			new ModelDocCompileOptions { CompileFunction = recorder.Function } );

		Assert.IsTrue( result.Success, result.Message );
		Assert.AreEqual( 1, recorder.Calls );
		StringAssert.Contains( recorder.LastText, "modeldoc30" );
	}

	[TestMethod]
	public void NullDocumentThrows()
	{
		Assert.ThrowsException<ArgumentNullException>(
			() => ModelDocCompiler.Compile( null, SourcePath ) );
	}
}
