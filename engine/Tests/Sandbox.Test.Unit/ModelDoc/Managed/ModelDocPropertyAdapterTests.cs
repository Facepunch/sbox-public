using Editor.ModelDoc;
using Sandbox;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using System;
using System.IO;
using System.Linq;

namespace ModelDocManagedTests;

[TestClass]
public class ModelDocPropertyAdapterTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	[TestMethod]
	public void PresenterRejectsCompiledModelResources()
	{
		var presenter = new ModelDocPresenter();

		var result = presenter.Load( Path.Combine( Path.GetTempPath(), "compiled-model.vmdl_c" ) );

		Assert.IsFalse( result.Succeeded );
		Assert.IsNull( presenter.Document );
		StringAssert.Contains( result.ErrorMessage, "source .vmdl" );
		Assert.AreEqual( "LoadFailed", result.Diagnostics.Single().Code );
	}

	[TestMethod]
	public void PresentsFriendlyGroupedPropertiesWithoutStructuralMembers()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
					{
						_class = "RootNode"
						children = [ ]
						model_archetype = ""
						primary_associated_entity = ""
						custom_fallback_name = "value"
					}
			}
			""" );

		var properties = ModelDocPropertyAdapter.GetProperties( document, document.RootNode, null );

		CollectionAssert.DoesNotContain( properties.Select( x => x.Name ).ToArray(), "_class" );
		CollectionAssert.DoesNotContain( properties.Select( x => x.Name ).ToArray(), "children" );

		var archetype = properties.Single( x => x.Name == "model_archetype" );
		Assert.AreEqual( "Preset", archetype.DisplayName );
		Assert.AreEqual( "Model", archetype.GroupName );

		var fallback = properties.Single( x => x.Name == "custom_fallback_name" );
		Assert.AreEqual( "Custom Fallback Name", fallback.DisplayName );
		Assert.IsNull( fallback.GroupName );
		Assert.AreEqual( "LOD Group", ModelDocPropertyAdapter.GetDisplayName( "LODGroup" ) );
	}

	[TestMethod]
	public void PresenterSupportsClipboardAndDeletingChildren()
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
								children =
								[
									{ _class = "RenderMeshFile" name = "idle" filename = "idle.fbx" },
								]
							},
						]
					}
			}
			""" );
		var presenter = new ModelDocPresenter( document );
		var list = document.RootNode.Children.Single();
		var child = list.Children.Single();

		presenter.CopyNode( child );
		presenter.Select( list.Path );
		presenter.PasteAsChild();

		Assert.AreEqual( 2, list.Children.Count );

		presenter.Select( list.Path );
		presenter.DeleteChildren();

		Assert.AreEqual( 0, list.Children.Count );
	}

	[TestMethod]
	public void LeavesComplexValuesReadOnlyInsteadOfCoercingThem()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					vector = [ 1.0, 2.0, 3.0 ]
					complex = { preserved = "data" }
				}
			}
			""" );

		var properties = ModelDocPropertyAdapter.GetProperties( document, document.RootNode, null )
			.ToDictionary( x => x.Name, StringComparer.Ordinal );

		Assert.IsFalse( properties["complex"].IsEditable );
		StringAssert.Contains( properties["complex"].ReadOnlyReason, "read-only" );
	}

	[TestMethod]
	public void TypedResourceValuesAreEditableAsText()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					animation_graph_name = resource:"animgraphs/old.vanmgrph"
				}
			}
			""" );

		var property = ModelDocPropertyAdapter.GetProperties( document, document.RootNode, null ).Single( x => x.Name == "animation_graph_name" );

		Assert.IsTrue( property.IsEditable );
		Assert.AreEqual( "animgraphs/old.vanmgrph", property.Text );
	}

	[TestMethod]
	public void PresenterEditsUseDocumentTransactionsAndPreserveUnknownMembers()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					flag = true
					preserved_unknown = "keep"
				}
			}
			""" );
		var presenter = new ModelDocPresenter( document );

		presenter.SetNodeProperty( document.RootNode, "flag", new Kv3BooleanValue( false ) );
		presenter.FinishContinuousEdit();

		Assert.IsFalse( ((Kv3BooleanValue)document.RootNode.GetMember( "flag" )).Value );
		Assert.AreEqual( "keep", ((Kv3StringValue)document.RootNode.GetMember( "preserved_unknown" )).Value );
		Assert.IsTrue( document.CanUndo );

		Assert.IsTrue( presenter.Undo() );
		Assert.IsTrue( ((Kv3BooleanValue)document.RootNode.GetMember( "flag" )).Value );
		Assert.AreEqual( "keep", ((Kv3StringValue)document.RootNode.GetMember( "preserved_unknown" )).Value );
	}

	[TestMethod]
	public void PresenterCoalescesContinuousEditsIntoOneUndoAction()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
					{
						_class = "RootNode"
						origin = [ 0.0, 0.0, 0.0 ]
						radius = 1.0
					}
			}
			""" );
		var presenter = new ModelDocPresenter( document );

		presenter.SetNodeProperty( document.RootNode, "origin", new Kv3ArrayValue(
		[
			new Kv3DoubleValue( 1 ),
			new Kv3DoubleValue( 2 ),
			new Kv3DoubleValue( 3 )
		] ) );
		presenter.SetNodeProperty( document.RootNode, "origin", new Kv3ArrayValue(
		[
			new Kv3DoubleValue( 4 ),
			new Kv3DoubleValue( 5 ),
			new Kv3DoubleValue( 6 )
		] ) );
		presenter.SetNodeProperty( document.RootNode, "radius", new Kv3DoubleValue( 8 ) );
		presenter.FinishContinuousEdit();

		Assert.IsTrue( presenter.Undo() );
		CollectionAssert.AreEqual(
			new double[] { 0, 0, 0 },
			((Kv3ArrayValue)document.RootNode.GetMember( "origin" )).Values
				.Cast<Kv3DoubleValue>()
				.Select( x => x.Value )
				.ToArray() );
		Assert.AreEqual( 1d, ((Kv3DoubleValue)document.RootNode.GetMember( "radius" )).Value );
		Assert.IsFalse( document.CanUndo );
	}

	[TestMethod]
	public void OffersManagedArchetypeChoices()
	{
		var document = ModelDocDocument.Parse( $$"""
				{{Header}}
				{
					rootNode =
						{
							_class = "RootNode"
							model_archetype = ""
						}
				}
				""" );
		var archetypes = ModelDocArchetypeCatalog.Parse( """
				<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->
				{
					archetype_list =
					[
						{ id = "default" friendly_name = "Generic" },
						{ id = "physics" friendly_name = "Physics" },
					]
				}
				""" );

		var property = ModelDocPropertyAdapter.GetProperties(
				document, document.RootNode, archetypes ).Single( x => x.Name == "model_archetype" );

		CollectionAssert.AreEqual( new[] { "default", "physics" }, property.SuggestedValues.ToArray() );
	}

	[TestMethod]
	public void PresenterOnlyOffersNodesValidForTheSelectedParent()
	{
		var presenter = new ModelDocPresenter( ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
					{
						_class = "RootNode"
						children = [ ]
					}
			}
			""" ) );

		var rootChoices = presenter.GetCreatableNodes().Select( node => node.SerializedName ).ToArray();
		CollectionAssert.Contains( rootChoices, "GameDataList" );
		CollectionAssert.DoesNotContain( rootChoices, "GenericGameData" );

		presenter.AddNode( "GameDataList" );
		var gameDataChoices = presenter.GetCreatableNodes().Select( node => node.SerializedName ).ToArray();
		CollectionAssert.Contains( gameDataChoices, "GenericGameData" );
	}

	[TestMethod]
	public void ClassifiesSchemaDrivenControlsAndDocumentPickerValues()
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
							_class = "AttachmentList"
							children =
							[
								{
									_class = "Attachment"
									name = "muzzle"
								},
							]
						},
						{
							_class = "AnimConstraintList"
							children =
							[
								{
									_class = "AnimConstraintParent"
									children =
									[
										{
											_class = "AnimConstraintAttachmentInput"
											parent_attachment = "muzzle"
										},
										{
											_class = "AnimConstraintBoneInput"
											weight = 0.5
										},
									]
								},
							]
						},
						{
							_class = "RenderMeshList"
							children =
							[
								{
									_class = "RenderMeshFile"
									filename = "models/test.fbx"
									import_scale = 1.0
								},
							]
						},
					]
				}
			}
			""" );

		var constraint = document.RootNode.Children.Single( x => x.ClassName == "AnimConstraintList" ).Children.Single();
		var attachmentInput = constraint.Children.Single( x => x.ClassName == "AnimConstraintAttachmentInput" );
		var attachmentProperty = ModelDocPropertyAdapter.GetProperties( document, attachmentInput, null )
			.Single( x => x.Name == "parent_attachment" );
		CollectionAssert.Contains( attachmentProperty.SuggestedValues.ToArray(), "muzzle" );

		var mesh = document.RootNode.Children.Single( x => x.ClassName == "RenderMeshList" ).Children.Single();
		var filename = ModelDocPropertyAdapter.GetProperties( document, mesh, null )
			.Single( x => x.Name == "filename" );
		CollectionAssert.Contains( filename.AssetExtensions.ToArray(), "fbx" );

		var importScale = ModelDocPropertyAdapter.GetProperties( document, mesh, null )
			.Single( x => x.Name == "import_scale" );
		Assert.IsTrue( importScale.Presets.Any( x => x.Label == "Meters" && x.Value == "39.37" ) );

		var boneInput = constraint.Children.Single( x => x.ClassName == "AnimConstraintBoneInput" );
		var weight = ModelDocPropertyAdapter.GetProperties( document, boneInput, null )
			.Single( x => x.Name == "weight" );
		Assert.IsTrue( weight.HasRange );
		Assert.AreEqual( 0.0d, weight.Minimum );
		Assert.AreEqual( 1.0d, weight.Maximum );
	}

	[TestMethod]
	public void RootOffersGraphAndSkeletonPickersBeforeTheyAreSet()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{ rootNode = { _class = "RootNode" children = [] } }
			""" );

		var properties = ModelDocPropertyAdapter.GetProperties( document, document.RootNode, null ).Select( x => x.Name ).ToArray();

		CollectionAssert.IsSubsetOf( new[] { "model_archetype", "animation_graph_name", "skeleton_name" }, properties );
	}

	[TestMethod]
	public void RawKv3ApplyKeepsClassAndChildren()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{ rootNode = { _class = "RootNode" children = [ { _class = "RenderMeshList" children = [ { _class = "RenderMeshFile" filename = "a.fbx" } ] } ] } }
			""" );
		var presenter = new ModelDocPresenter( document );
		var mesh = document.RootNode.Children.Single().Children.Single();
		var edited = new Kv3ObjectValue();
		edited.Members.Add( new Kv3Member( "_class", new Kv3StringValue( "RenderMeshFile" ) ) );
		edited.Members.Add( new Kv3Member( "filename", new Kv3StringValue( "b.fbx" ) ) );
		edited.Members.Add( new Kv3Member( "note", new Kv3StringValue( "hi" ) ) );

		Assert.IsTrue( presenter.SetNodeMembers( mesh, edited ) );

		mesh = document.RootNode.Children.Single().Children.Single();
		Assert.AreEqual( "RenderMeshFile", mesh.ClassName );
		Assert.AreEqual( "b.fbx", ((Kv3StringValue)mesh.GetMember( "filename" )).Value );
		Assert.AreEqual( "hi", ((Kv3StringValue)mesh.GetMember( "note" )).Value );
	}

	[TestMethod]
	public void LegacyAnimationHasNoEditableProperties()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{ rootNode = { _class = "RootNode" children = [ { _class = "AnimationList" default_root_bone_name = "pelvis" children = [] } ] } }
			""" );

		Assert.AreEqual( 0, ModelDocPropertyAdapter.GetProperties( document, document.RootNode.Children.Single(), null ).Count );
	}
}
