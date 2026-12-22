using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using System.Collections.Immutable;
using Sandbox.CodeUpgrader;

namespace CompilingTests;

public partial class CodeArchiveTest
{
	static CodeArchive LegacyPanelArchive()
	{
		var archive = new CodeArchive { CompilerName = "test", Configuration = new Compiler.Configuration() };
		archive.References.Add( "Sandbox.Engine" );
		archive.References.Add( "Sandbox.System" );
		archive.References.Add( "Microsoft.AspNetCore.Components" );
		return archive;
	}

	[TestMethod]
	public async Task LegacyPanelSceneAndDrawApisUpgradeWithoutChangingTheArchive()
	{
		var archive = LegacyPanelArchive();
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			using Sandbox;
			using Sandbox.UI;
			using Sandbox.Rendering;
			public class GenericComponent<T> : Component { }
			public class Hud : Panel, IPanelDraw
			{
				public string SceneName => Scene.Name;
				public string OptionalName => Scene?.Name;
				public GameObject Owner => GameObject;
				public Scene OwnerScene => Scene;
				public object Components() => Scene.GetAllComponents<Component>();
				public object NestedTypes() => Scene.GetAllComponents<GenericComponent<Scene>>();
				public virtual void Draw( CommandList commands ) { commands.Attributes.Set( "Opacity", 1.0f ); }
			}
			""", path: "Hud.cs" ) );
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			using Sandbox.Rendering;
			public class ChildHud : Hud
			{
				public override void Draw( CommandList commands ) { base.Draw( commands: commands ); }
				public void Render( CommandList cl ) => Draw( commands: cl );
			}
			""", path: "ChildHud.cs" ) );
		archive = new CodeArchive( archive.Serialize() );
		var before = archive.Serialize();
		var output = await CompileAndTest( archive );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
		CollectionAssert.AreEqual( before, archive.Serialize(), "Compatibility edits belong to the compilation, not the published archive." );
	}

	[TestMethod]
	public async Task LegacyPanelDrawKeepsEngineCommandsForTextAndSharedHelpers()
	{
		var archive = LegacyPanelArchive();
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			using Sandbox;
			using Sandbox.UI;
			using Sandbox.Rendering;
			public class Hud : Panel, IPanelDraw
			{
				void IPanelDraw.Draw( CommandList cl )
				{
					var __draw = Scene.Name;
					cl.Attributes.GrabFrameTexture( "FrameBufferCopyTexture", Graphics.DownsampleMethod.None );
					cl.DrawText( default(TextRendering.Scope), default, TextFlag.Center, 45f );
					Icons.Draw( cl, __draw );
				}
			}
			public class Icon : Panel, IPanelDraw
			{
				public void Draw( CommandList commands ) => Icons.Draw( commands, Scene.Name );
			}
			public class AsyncIcon : Panel, IPanelDraw
			{
				public async void Draw( CommandList commands )
				{
					Icons.Draw( commands, Scene.Name );
					await System.Threading.Tasks.Task.CompletedTask;
				}
			}
			""", path: "Hud.cs" ) );
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			using Sandbox.Rendering;
			public static class Icons
			{
				public static void Draw( CommandList list, string name ) { }
			}
			""", path: "Icons.cs" ) );
		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
	}

	[TestMethod]
	public async Task LegacyHudPainterListCanBeStoredAsAnEngineCommandList()
	{
		var archive = LegacyPanelArchive();
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			using Sandbox.Rendering;
			public class Helper
			{
				public Helper( CommandList commands ) { }
			}
			public static class Hud
			{
				static CommandList queued;
				public static void Queue( HudPainter hud ) => queued = hud.list;
				public static void Flush( HudPainter hud ) => Submit( hud.list );
				public static Helper Create( HudPainter hud ) => new Helper( hud.list );
				public static Helper CreateImplicit( HudPainter hud ) => new( hud.list );
				static void Submit( CommandList commands ) { }
				public static PaintCommandList Paint( HudPainter hud ) => hud.list;
			}
			""", path: "Hud.cs" ) );
		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
	}

	[TestMethod]
	public async Task LegacyRazorPanelSceneApisUpgradeAfterRazorGeneration()
	{
		var archive = LegacyPanelArchive();
		archive.AdditionalFiles.Add( new( """
			@using Sandbox
			@using Sandbox.UI
			@using Sandbox.Rendering
			@inherits Panel
			@implements IPanelDraw
			<root><label>@Scene.Name</label><label>@GameObject.Name</label></root>
			@code {
				void IPanelDraw.Draw( CommandList commands ) { commands.Attributes.Set( "Opacity", 1.0f ); }
			}
			""", "Hud.razor" ) );
		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
	}

	[TestMethod]
	public async Task PanelMigrationPreservesTypeUsesShadowedNamesAndUnrelatedDrawOverloads()
	{
		var archive = LegacyPanelArchive();
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( """
			using Sandbox;
			using Sandbox.UI;
			using Sandbox.Rendering;
			public class Hud : Panel, IPanelDraw
			{
				public string BrokenOldUse => Scene.Name;
				public System.Type SceneType => typeof(Scene);
				public string NameOfType => nameof(GameObject);
				public string Local() { string Scene = "scene", GameObject = "owner"; return Scene + GameObject; }
				public void Draw( PaintCommandList commands ) { }
				public void Draw( CommandList commands ) { }
			}
			public class Shadowed : Panel
			{
				public string Scene => "shadow";
				public string GameObject => "shadow";
				public string Value => Scene + GameObject;
			}
			""", path: "Hud.cs" ) );
		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
	}

	[TestMethod]
	public async Task PanelMigrationHandlesMoreThanOneHundredDocuments()
	{
		var archive = LegacyPanelArchive();
		for ( int i = 0; i < 101; ++i )
		{
			archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText(
				$"using Sandbox; class Hud{i} : Sandbox.UI.Panel {{ public string Title => Scene.Name; }}", path: $"Hud{i}.cs" ) );
		}

		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics.Take( 3 ) ) );
	}

	[TestMethod]
	public async Task PanelMigrationHandlesMoreThanOneHundredReferencesInOneDocument()
	{
		var archive = LegacyPanelArchive();
		var properties = string.Join( "\n", Enumerable.Range( 0, 120 ).Select( i => $"public string Name{i} => Scene.Name;" ) );
		archive.SyntaxTrees.Add( CSharpSyntaxTree.ParseText( "using Sandbox; using Sandbox.UI; public class Hud : Panel { " + properties + " }", path: "Hud.cs" ) );
		var output = await CompileAndTest( new CodeArchive( archive.Serialize() ) );
		Assert.IsTrue( output.Successful, string.Join( "\n", output.Diagnostics ) );
	}
	[TestMethod]
	public async Task PanelMigrationAnalyzerToleratesUnresolvedAndArrayParameterTypes()
	{
		var tree = CSharpSyntaxTree.ParseText( "class ArrayDraw { public void Draw(string[] commands) {} } class UnresolvedDraw { public void Draw(Missing commands) {} }" );
		var compilation = CSharpCompilation.Create( "IncompleteProject", [tree], FrameworkReferences.All.Values,
			new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );
		var diagnostics = await compilation.WithAnalyzers( ImmutableArray.Create<DiagnosticAnalyzer>( new PanelApiAnalyzer() ) ).GetAnalyzerDiagnosticsAsync();
		Assert.AreEqual( 0, diagnostics.Length, string.Join( "\n", diagnostics ) );
	}

}
