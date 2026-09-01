using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using System.Linq;

namespace ModelDocEditingTests;

[TestClass]
public class ModelDocArchetypeTests
{
	private const string ModelHeader = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	private const string Archetypes = """
		<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->
		{
			archetype_list =
			[
				{
					id = "default"
					friendly_name = "Generic"
					check_list = []
				},
				{
					id = "physics"
					base = "default"
					friendly_name = "Physics"
					default_entity = "prop_physics"
					check_list =
					[
						{
							id = "check_prop_data"
							should_have_prop_data = true
						},
					]
				},
			]
		}
		""";

	[TestMethod]
	public void ParsesInheritedArchetypeConfiguration()
	{
		var catalog = ModelDocArchetypeCatalog.Parse( Archetypes );
		var physics = catalog.Archetypes.Single( x => x.Id == "physics" );

		Assert.AreEqual( "check_prop_data", physics.Checks.Single().Id );
	}

	[TestMethod]
	public void ReportsMissingConfiguredPropData()
	{
		var catalog = ModelDocArchetypeCatalog.Parse( Archetypes );
		var document = ModelDocDocument.Parse( $$"""
			{{ModelHeader}}
			{
				rootNode =
					{
						_class = "RootNode"
						model_archetype = "physics"
						children = []
					}
			}
			""" );

		var diagnostic = ModelDocArchetypeAnalyzer.Analyze( document, catalog ).Single();

		Assert.AreEqual( "ArchetypePropData", diagnostic.Code );
		StringAssert.Contains( diagnostic.Message, "requires prop_data" );
	}

	[TestMethod]
	public void FixesConfiguredPropDataAndSupportsUndo()
	{
		var catalog = ModelDocArchetypeCatalog.Parse( Archetypes );
		var document = ModelDocDocument.Parse( $$"""
			{{ModelHeader}}
			{
				rootNode =
					{
						_class = "RootNode"
						model_archetype = "physics"
						children = []
					}
			}
			""" );

		Assert.IsTrue( ModelDocArchetypeFixes.FixPropData( document, catalog ) );
		Assert.IsFalse( ModelDocArchetypeAnalyzer.Analyze( document, catalog ).Any() );
		Assert.IsTrue( document.RootNode.Children
			.Single( x => x.ClassName == "GameDataList" )
			.Children
			.Any( x => x.ClassName == "GenericGameData" &&
				x.GetMember( "game_class" ) is Kv3StringValue { Value: "prop_data" } ) );

		document.Undo();
		Assert.IsTrue( ModelDocArchetypeAnalyzer.Analyze( document, catalog ).Any() );
	}

	[TestMethod]
	public void RunsAndFixesConfiguredSourceChecks()
	{
		var catalog = ModelDocArchetypeCatalog.Parse( """
			<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->
			{
				archetype_list =
				[
					{
						id = "default"
						friendly_name = "Generic"
						check_list =
						[
							{ id = "check_has_attachment" attachment_name = "muzzle" },
							{ id = "check_consistent_eyes" },
						]
					},
				]
			}
			""" );
		var document = ModelDocDocument.Parse( $$"""
			{{ModelHeader}}
			{
				rootNode =
					{
						_class = "RootNode"
						model_archetype = "default"
						children = []
					}
			}
			""" );

		var diagnostics = ModelDocArchetypeAnalyzer.Analyze( document, catalog );
		CollectionAssert.AreEquivalent(
			new[] { "ArchetypeAttachment", "ArchetypeEyes" },
			diagnostics.Select( x => x.Code ).ToArray() );

		Assert.IsTrue( ModelDocArchetypeFixes.FixAttachment( document, catalog ) );
		Assert.IsTrue( ModelDocArchetypeFixes.FixEyes( document, catalog ) );
		Assert.IsFalse( ModelDocArchetypeAnalyzer.Analyze( document, catalog ).Any() );
	}
}
