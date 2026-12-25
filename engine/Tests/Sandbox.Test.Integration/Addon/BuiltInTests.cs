using Sandbox.Engine;
using Sandbox.Modals;
using Sandbox.ModelDoc.Document;
using Sandbox.UI;
using System;
using System.Collections.Generic;

namespace AddonTests
{
	[TestClass]
	public class BuiltInTest
	{
		/// <summary>
		/// Built-in projects must not have any compile-time warnings.
		/// </summary>
		[TestMethod]
		public async Task NoWarnings()
		{
			await Project.InitializeBuiltIn( false );

			// Configs in the two addon paths must retain all the engine's automatic projects.
			foreach ( var ident in new[] { "local.menu", "local.toolbase", "local.actiongraph", "local.shadergraph", "local.moviemaker", "local.hammer", "local.animgraph" } )
			{
				var project = Project.FindByIdent( ident );
				Assert.IsNotNull( project, $"Built-in project {ident} wasn't discovered" );
				Assert.IsTrue( project.IsBuiltIn && project.Active, $"Built-in project {ident} wasn't activated" );
			}

			await Project.CompileAsync();

			var warnings = Project.All
				.Where( x => x.Compiler is not null )
				.SelectMany( x => x.Compiler.Diagnostics )
				.Where( x => x.Severity > Microsoft.CodeAnalysis.DiagnosticSeverity.Info )
				.ToArray();

			Assert.AreEqual( 0, warnings.Length,
				$"Built-in projects had compile-time warnings.{Environment.NewLine}" +
					string.Join( $"{Environment.NewLine}  ", warnings.Select( x => x.ToString() ) ) );

			// The menu builds to one assembly, its editor code only builds when the menu project is open.
			// The environment-rule tests cover headless game startup separately.
			if ( !Application.IsHeadless )
			{
				var menu = Project.All.FirstOrDefault( x => x.Config.Ident == "menu" );
				Assert.IsNotNull( menu, "Menu project wasn't loaded" );
				Assert.AreEqual( 1, menu.AssemblyFileSystem.FindFile( "/", "*.dll", true ).Count() );
			}
		}

		// IValid re-implemented explicitly, which the IValid.IsValid() extension would dispatch to
		sealed class ValidProbePanel : Panel, IValid
		{
			public List<GlobalContext> ValidContexts { get; } = new();

			bool IValid.IsValid
			{
				get
				{
					ValidContexts.Add( GlobalContext.Current );
					return true;
				}
			}
		}

		[TestMethod]
		public async Task FriendsListDoesNotRunItsAnchorsCode()
		{
			await Project.InitializeBuiltIn();
			await Project.CompileAsync();

			var loader = new PackageLoader( "MenuContextTest", GetType().Assembly ) { MenuMode = true };
			var enroller = loader.CreateEnroller( "menu" );
			var root = new RootPanel();

			try
			{
				enroller.LoadPackage( "local.menu" );

				var modalType = enroller.GetLoadedAssemblies()
					.Select( x => x.Assembly.GetType( "MenuProject.Modals.FriendsListModal" ) )
					.Single( x => x is not null );

				var anchor = new ValidProbePanel { Parent = root };

				using ( GlobalContext.MenuScope() )
				{
					var modal = (Panel)Activator.CreateInstance( modalType, new FriendsListModalOptions { Anchor = new() { Panel = anchor } } );
					modal.Tick();
					modal.Delete( true );
				}

				Assert.IsFalse( anchor.ValidContexts.Contains( GlobalContext.Menu ), "The menu ran a game panel's IValid" );
			}
			finally
			{
				root.Delete( true );
				enroller.Dispose();
				loader.Dispose();
				PackageManager.UnmountAll();
			}
		}

		/// <summary>
		/// A new body group choice has no saved mesh list. Clicking a mesh in ModelDoc's checklist must save the first one.
		/// </summary>
		[TestMethod]
		public async Task ModelDocChecklistAssignsFirstBodyGroupMesh()
		{
			Project.Clear();
			await Project.InitializeBuiltIn();
			Assert.IsTrue( await Project.CompileAsync(), "Built-in projects failed to compile" );

			var previousTypes = Sandbox.Internal.GlobalToolsNamespace.EditorTypeLibrary;
			var loader = new PackageLoader( "ModelDocChecklistTest", GetType().Assembly ) { ToolsMode = true };
			var enroller = loader.CreateEnroller( "tools" );
			var root = new RootPanel();

			try
			{
				ToolsDll.CreateEditorTypeLibrary();
				var types = Sandbox.Internal.GlobalToolsNamespace.EditorTypeLibrary;
				enroller.LoadPackage( "local.toolbase" );
				foreach ( var loaded in enroller.GetLoadedAssemblies() )
					types.AddAssembly( loaded.Assembly, true );

				var document = ModelDocDocument.CreateEmpty();
				var renderMeshes = document.CreateNode( "RenderMeshList", document.RootNode );
				document.CreateNode( "RenderMeshFile", renderMeshes ).Rename( "helmet" );
				var groups = document.CreateNode( "BodyGroupList", document.RootNode );
				var group = document.CreateNode( "BodyGroup", groups );
				var choice = document.CreateNode( "BodyGroupChoice", group );
				var before = document.Serialize();

				var presenter = types.Create<object>( "ModelDocPresenter", [document] );
				var sheet = types.Create<SerializedObject>( "ModelDocSerializedObject", [presenter, choice, null] );
				var meshes = sheet.GetProperty( "meshes" );
				Assert.IsNotNull( meshes, "A new body group choice has nowhere to assign meshes." );

				// The property sheet makes each row's control with this
				var checklist = root.AddChild( BaseControl.CreateFor( meshes ) );
				var chip = checklist.Descendants.SingleOrDefault( x => x.HasClass( "chip" ) );
				Assert.IsNotNull( chip, "The render mesh isn't offered in the checklist." );
				Assert.IsFalse( chip.HasClass( "checked" ) );
				Assert.AreEqual( before, document.Serialize(), "Showing the checklist changed the document." );

				chip.DispatchEventImmediate( new MousePanelEvent( "onclick", chip, "mouseleft" ) );

				Assert.IsTrue( chip.HasClass( "checked" ) );
				var saved = ModelDocDocument.Parse( document.Serialize() ).RootNode.SelfAndDescendants()
					.Single( x => x.ClassName == "BodyGroupChoice" );
				Assert.IsTrue( saved.TryGetMember( "meshes", out var value ), "Clicking the mesh didn't save it." );
				Assert.AreEqual( "helmet", ((Kv3StringValue)((Kv3ArrayValue)value).Values.Single()).Value );

				Assert.IsTrue( document.CanUndo, "Clicking the mesh didn't commit an edit." );
				document.Undo();
				Assert.AreEqual( before, document.Serialize() );
				Assert.IsFalse( document.CanUndo, "One click made more than one undo step." );
			}
			finally
			{
				root.Delete( true );
				enroller.Dispose();
				loader.Dispose();
				Sandbox.Internal.GlobalToolsNamespace.EditorTypeLibrary = previousTypes;
				Sandbox.Internal.TypeLibrary.Editor = previousTypes;
				Project.Clear();
			}
		}
	}
}
