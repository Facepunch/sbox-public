using System;
using System.IO;
using System.Linq;
using Sandbox;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Schema;

namespace ModelDocDocumentTests;

[TestClass]
public class ModelDocDocumentTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";
	private const string ModelDoc29Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc29:version{3cec427c-1b0e-4d48-a90a-0436f33a6041} -->";

	[TestMethod]
	public void ParsesCanonicalEnvelopeAndKeepsCurrentRoundTripSemanticAndStable()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					children = [ ]
					extra_custom_root_data = resource:"models/example.vmdl"
				}
				extra_data =
				{
					author = "test"
				}
			}
			""" );

		Assert.AreEqual( "RootNode", document.RootNode.ClassName );
		Assert.IsInstanceOfType( ((Kv3ObjectValue)document.Kv3.Root).Find( "extra_data" )?.Value, typeof( Kv3ObjectValue ) );
		Assert.IsFalse( document.IsDirty );
		Assert.IsTrue( document.Diagnostics.Any( d => d.Code == "PreservedCustomTransferData" ) );

		var first = document.Serialize();
		var second = ModelDocDocument.Parse( first ).Serialize();
		Assert.AreEqual( first, second );
		Assert.IsTrue( document.Kv3.SemanticEquals( Kv3TextSerializer.Parse( first ) ) );
	}

	[TestMethod]
	public void PreservesUnknownClassesAndKeysWithClassifiedDiagnostics()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					children =
					[
						{
							_class = "FutureNode"
							future_value = resource:"models/future.vmdl"
						},
					]
				}
			}
			""" );

		var unknown = document.RootNode.Children.Single();
		Assert.IsFalse( unknown.IsKnownClass );
		Assert.IsTrue( document.Diagnostics.Any( d => d.Code == "PreservedUnknownClass" && d.Path.EndsWith( "children[0]" ) ) );
		Assert.IsFalse( document.Diagnostics.Any( d => d.Severity == ModelDocDiagnosticSeverity.Error ) );

		var written = document.Serialize();
		StringAssert.Contains( written, "_class = \"FutureNode\"" );
		StringAssert.Contains( written, "future_value = resource:\"models/future.vmdl\"" );
	}

	[TestMethod]
	public void UpgradesLegacyDocumentsAndMarksTheUnsavedUpgradeDirty()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{ModelDoc29Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					children = [ ]
				}
			}
			""" );

		Assert.AreEqual( "modeldoc30", document.Kv3.Header.FormatName );
		Assert.IsTrue( document.IsDirty );
		Assert.IsFalse( document.HasUnsavedEdits );
		document.RootNode.SetMember( "disabled", new Kv3BooleanValue( true ) );
		Assert.IsTrue( document.HasUnsavedEdits );
		document.ResetToSavedBaseline();
		Assert.IsFalse( document.HasUnsavedEdits );
		Assert.IsTrue( document.IsDirty );
		var first = document.Serialize();
		Assert.AreEqual( first, ModelDocDocument.Parse( first ).Serialize() );

		document.AcceptSavedBaseline();
		Assert.IsFalse( document.IsDirty );
	}

	[TestMethod]
	public void EditsValidateSchemaAndSupportUndoRedo()
	{
		var document = ModelDocDocument.Parse( EmptyDocument );
		var root = document.RootNode;

		Assert.ThrowsException<ModelDocEditException>( () => document.CreateNode( "GameDataNode", root ) );
		Assert.ThrowsException<ModelDocEditException>( () => root.SetMember( "disabled", new Kv3StringValue( "false" ) ) );

		document.ExecuteEdit( "Add game data", doc =>
		{
			var gameDataList = doc.CreateNode( "GameDataList", doc.RootNode );
			var gameData = doc.CreateNode( "GenericGameData", gameDataList );
			gameData.Rename( "physics_settings" );
			gameData.SetMember( "custom_value", new Kv3IntValue( 7 ) );
		} );

		Assert.IsTrue( document.IsDirty );
		Assert.IsTrue( document.CanUndo );
		Assert.AreEqual( "Add game data", document.UndoDescription );
		Assert.AreEqual( "GameDataList", document.RootNode.Children.Single().ClassName );
		Assert.AreEqual( "physics_settings", ((Kv3StringValue)document.RootNode.Children.Single().Children.Single().GetMember( "name" )).Value );

		document.Undo();
		Assert.AreEqual( 0, document.RootNode.Children.Count );
		Assert.IsFalse( document.IsDirty );
		Assert.AreEqual( "Add game data", document.RedoDescription );

		document.Redo();
		Assert.AreEqual( "GameDataList", document.RootNode.Children.Single().ClassName );
		Assert.IsTrue( document.CanUndo );

		document.AcceptSavedBaseline();
		document.RootNode.SetMember( "disabled", new Kv3BooleanValue( true ) );
		Assert.IsTrue( document.IsDirty );
		document.ResetToSavedBaseline();
		Assert.IsFalse( document.IsDirty );
		Assert.IsFalse( document.RootNode.TryGetMember( "disabled", out _ ) );
	}

	[TestMethod]
	public void CreationOmitsNativeOmitDefaultAndNoAutoSerializeAttributes()
	{
		var document = ModelDocDocument.Parse( EmptyDocument );
		var node = document.CreateNode( "GameDataList", document.RootNode );

		Assert.IsFalse( node.TryGetMember( "disabled", out _ ) );
		Assert.IsFalse( node.TryGetMember( "node_name", out _ ) );
	}

	[TestMethod]
	public void NamesTheCompilerRejectsAreReportedAndNeverWritten()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					children =
					[
						{
							_class = "RenderMeshList"
							children = [ { _class = "RenderPrimitiveBox" name = "lod 0" } ]
						},
					]
				}
			}
			""" );

		var mesh = document.RootNode.Children.Single().Children.Single();
		Assert.AreEqual( mesh.Path, document.Diagnostics.Single( d => d.Code == "NameInvalid" ).Path );

		mesh.Rename( "lod-1.high" );
		Assert.AreEqual( "lod_1_high", mesh.Name );
		Assert.IsFalse( document.Diagnostics.Any( d => d.Code == "NameInvalid" ) );
	}

	[TestMethod]
	public void RemoveMemberRemovesFirstOccurrenceUnlessAllAreRequested()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
					{
						_class = "RootNode"
						custom = 1
						custom = 2
						custom = 3
					}
			}
			""" );

		Assert.IsTrue( document.RootNode.RemoveMember( "custom" ) );
		CollectionAssert.AreEqual(
			new long[] { 2, 3 },
			document.RootNode.Members
				.Where( member => member.Name == "custom" )
				.Select( member => ((Kv3IntValue)member.Value).Value )
				.ToArray() );

		Assert.IsTrue( document.RootNode.RemoveMember( "custom", allOccurrences: true ) );
		Assert.IsFalse( document.RootNode.TryGetMember( "custom", out _ ) );
	}

	[TestMethod]
	public void SavesAtomicallyReloadsAndAcceptsBaseline()
	{
		var repositoryRoot = FindRepositoryRoot();
		var directory = Path.Combine( repositoryRoot, "engine", "Tests", "Sandbox.Test.Unit", "ModelDoc", "Document" );
		var path = Path.Combine( directory, $".modeldoc-document-{Guid.NewGuid():N}.vmdl" );

		try
		{
			var document = ModelDocDocument.Parse( EmptyDocument );
			document.RootNode.SetMember( "disabled", new Kv3BooleanValue( true ) );
			var expected = document.Serialize();

			document.Save( path );

			Assert.IsTrue( File.Exists( path ) );
			Assert.IsFalse( document.IsDirty );
			Assert.AreEqual( Path.GetFullPath( path ), document.SourcePath );
			Assert.AreEqual( expected, File.ReadAllText( path ) );
			Assert.AreEqual( expected, ModelDocDocument.Load( path ).Serialize() );
			Assert.AreEqual( 0, Directory.EnumerateFiles( directory, $".{Path.GetFileName( path )}.*.tmp" ).Count() );

			document.RootNode.SetMember( "disabled", new Kv3BooleanValue( false ) );
			var replacement = document.Serialize();
			document.Save();
			Assert.AreEqual( replacement, File.ReadAllText( path ) );
			Assert.IsFalse( document.IsDirty );
		}
		finally
		{
			if ( File.Exists( path ) )
				File.Delete( path );
		}
	}

	[TestMethod]
	public void ExportPreservesTheOpenDocumentAndRejectsItsSourcePath()
	{
		var directory = Directory.CreateTempSubdirectory( "sbox-modeldoc-" );
		var source = Path.Combine( directory.FullName, "source.vmdl" );
		var copy = Path.Combine( directory.FullName, "copy.vmdl" );
		try
		{
			var document = ModelDocDocument.Parse( EmptyDocument );
			document.Save( source );
			document.ExecuteEdit( "Rename", doc => doc.RootNode.SetMember( "note", new Kv3StringValue( "edited" ) ) );
			document.Export( copy );

			Assert.AreEqual( document.Serialize(), File.ReadAllText( copy ) );
			Assert.AreEqual( source, document.SourcePath );
			Assert.IsTrue( document.HasUnsavedEdits );
			Assert.IsTrue( document.CanUndo );
			Assert.ThrowsException<InvalidOperationException>( () => document.Export( source ) );
			Assert.IsTrue( document.SourceMatchesDisk() );
		}
		finally
		{
			File.Delete( copy );
			File.Delete( source );
			directory.Delete();
		}
	}

	[TestMethod]
	public void SavingAStalePrefabKeepsTheNewerFileAndLocalUndoHistory()
	{
		var directory = Directory.CreateTempSubdirectory( "sbox-modeldoc-" );
		var path = Path.Combine( directory.FullName, "shared.vmdl_prefab" );

		try
		{
			ModelDocDocument.Parse( EmptyDocument ).Save( path );
			var firstWindow = ModelDocDocument.Load( path );
			var secondWindow = ModelDocDocument.Load( path );
			Assert.IsTrue( firstWindow.SourceMatchesDisk() );

			firstWindow.ExecuteEdit( "Rename", doc => doc.RootNode.SetMember( "note", new Kv3StringValue( "first" ) ) );
			secondWindow.ExecuteEdit( "Rename", doc => doc.RootNode.SetMember( "note", new Kv3StringValue( "second" ) ) );
			firstWindow.Save();
			Assert.IsTrue( firstWindow.SourceMatchesDisk() );
			Assert.IsTrue( firstWindow.CanUndo );
			Assert.IsFalse( secondWindow.SourceMatchesDisk() );

			Assert.ThrowsException<IOException>( secondWindow.Save );
			Assert.IsTrue( secondWindow.IsDirty );
			Assert.IsTrue( secondWindow.CanUndo );
			Assert.AreEqual( firstWindow.Serialize(), File.ReadAllText( path ) );
		}
		finally
		{
			File.Delete( path );
			directory.Delete();
		}
	}

	[TestMethod]
	public void ReparentsAndRemovesChildrenWithoutRebuildingTheirDom()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					children =
					[
						{
							_class = "GameDataList"
							children =
							[
								{
									_class = "GenericGameData"
									name = "preserved"
									custom_value = 7
								},
								{
									_class = "Folder"
									children = [ ]
								},
							]
						},
					]
				}
			}
			""" );

		document.ExecuteEdit( "Move generic game data", doc =>
		{
			var source = doc.RootNode.Children[0];
			source.Children[0].Reparent( source.Children[1] );
		} );

		Assert.AreEqual( 1, document.RootNode.Children[0].Children.Count );
		var moved = document.RootNode.Children[0].Children.Single().Children.Single();
		Assert.AreEqual( "preserved", ((Kv3StringValue)moved.GetMember( "name" )).Value );
		Assert.AreEqual( 7L, ((Kv3IntValue)moved.GetMember( "custom_value" )).Value );

		document.Undo();
		Assert.AreEqual( "GenericGameData", document.RootNode.Children[0].Children[0].ClassName );

		document.ExecuteEdit( "Remove generic game data", doc =>
		{
			doc.RootNode.Children[0].Children[0].Remove();
		} );
		Assert.AreEqual( 1, document.RootNode.Children[0].Children.Count );
		document.Undo();
		Assert.AreEqual( "GenericGameData", document.RootNode.Children[0].Children[0].ClassName );
	}

	[TestMethod]
	public void ParseFailuresExposePathDiagnostics()
	{
		var diagnostics = Assert.ThrowsException<ModelDocDocumentException>( () => ModelDocDocument.Parse( "not kv3" ) ).Diagnostics;
		Assert.AreEqual( 1, diagnostics.Count );
		Assert.AreEqual( "ParseFailed", diagnostics[0].Code );
		Assert.AreEqual( "$", diagnostics[0].Path );
		Assert.AreEqual( ModelDocDiagnosticSeverity.Error, diagnostics[0].Severity );
	}

	[TestMethod]
	public void ShippedCorpusLoadsUpgradesAndSavesWithoutSemanticLoss()
	{
		var repositoryRoot = FindRepositoryRoot();
		var files = Directory.EnumerateFiles( Path.Combine( repositoryRoot, "game" ), "*.vmdl", SearchOption.AllDirectories )
			.Order( StringComparer.Ordinal )
			.ToArray();

		Assert.IsTrue( files.Length > 0, "No shipped .vmdl files were found." );
		var uncoveredKeys = new System.Collections.Generic.SortedSet<string>( StringComparer.Ordinal );

		foreach ( var (file, source) in ShippedFiles.Read( files, File.ReadAllText ) )
		{
			var relativePath = Path.GetRelativePath( repositoryRoot, file );
			var sourceKv3 = Kv3TextSerializer.Parse( source );

			if ( !sourceKv3.Header.FormatName.StartsWith( "modeldoc", StringComparison.Ordinal ) )
			{
				var diagnostics = Assert.ThrowsException<ModelDocDocumentException>( () => ModelDocDocument.Parse( source ),
					$"{relativePath} unexpectedly parsed as a ModelDoc envelope." ).Diagnostics;
				Assert.IsTrue( diagnostics.Any( d => d.Code == "UnsupportedFormat" ),
					$"{relativePath} was not explicitly diagnosed as a non-ModelDoc VMDL." );
				continue;
			}

			var document = ModelDocDocument.Load( file );
			var firstSave = document.Serialize();
			var secondDocument = ModelDocDocument.Parse( firstSave );
			var secondSave = secondDocument.Serialize();

			Assert.AreEqual( ModelDocFormats.Current.Name, document.Kv3.Header.FormatName, $"{relativePath} was not upgraded to modeldoc30." );
			Assert.AreEqual( firstSave, secondSave, $"{relativePath} was not idempotent after managed load/save." );
			Assert.IsTrue( document.Kv3.SemanticEquals( secondDocument.Kv3 ), $"{relativePath} changed semantically through managed load/save." );
			Assert.IsFalse( document.Diagnostics.Any( d => d.Severity == ModelDocDiagnosticSeverity.Error ),
				$"{relativePath} has schema errors:\n{string.Join( "\n", document.Diagnostics.Where( d => d.Severity == ModelDocDiagnosticSeverity.Error ) )}" );
			Assert.IsFalse( document.Diagnostics.Any( d => d.Code == "PreservedUnknownClass" ),
				$"{relativePath} uses classes not covered by the generated schema:\n{string.Join( "\n", document.Diagnostics.Where( d => d.Code == "PreservedUnknownClass" ) )}" );
			uncoveredKeys.UnionWith( document.Diagnostics
				.Where( d => d.Code == "PreservedUnknownKey" )
				.Select( d => d.Message ) );

			if ( string.Equals( sourceKv3.Header.FormatName, ModelDocFormats.Current.Name, StringComparison.Ordinal ) )
			{
				Assert.IsTrue( sourceKv3.SemanticEquals( Kv3TextSerializer.Parse( firstSave ) ),
					$"{relativePath} changed semantically without requiring an upgrade." );
			}
		}

		Assert.AreEqual( 0, uncoveredKeys.Count,
			$"Shipped content uses keys not covered by static, dynamic, game-data, or custom-transfer handling:\n{string.Join( "\n", uncoveredKeys )}" );
	}

	private static string EmptyDocument => $$"""
		{{Header}}
		{
			rootNode =
			{
				_class = "RootNode"
				children = [ ]
			}
		}
		""";

	private static string FindRepositoryRoot()
	{
		foreach ( var startingPath in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory } )
		{
			for ( var directory = new DirectoryInfo( startingPath ); directory is not null; directory = directory.Parent )
			{
				if ( Directory.Exists( Path.Combine( directory.FullName, "engine" ) ) &&
					Directory.Exists( Path.Combine( directory.FullName, "game" ) ) )
				{
					return directory.FullName;
				}
			}
		}

		throw new DirectoryNotFoundException( "Could not locate the repository root." );
	}
}
