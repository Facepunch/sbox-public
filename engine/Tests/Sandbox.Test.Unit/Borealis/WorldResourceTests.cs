using Borealis.Source2.World;
using System.Collections.Generic;

namespace BorealisTests;

[TestClass]
public class WorldResourceTests
{
	[TestMethod]
	public void EntityValuesAndAttributesPreserveNumericVectors()
	{
		var entity = MapEntity.FromKv3( new()
		{
			["values"] = new Dictionary<string, object>
			{
				["classname"] = "example",
				["origin"] = new object[] { 1u, -2L, 3.5f }
			},
			["attributes"] = new Dictionary<string, object>
			{
				["size"] = new object[] { 8UL, 16 },
				["color"] = new object[] { (byte)255, 64u, 0L, 128.0 }
			}
		} );

		Assert.AreEqual( "example", entity.ClassName );
		Assert.AreEqual( "1 -2 3.5", MapEntity.Format( entity.Origin ) );
		Assert.AreEqual( "8 16", MapEntity.Format( entity["size"] ) );
		Assert.AreEqual( "255 64 0 128", MapEntity.Format( entity["color"] ) );
	}

	[TestMethod]
	public void WorldTintsDistinguishPackedSrgbFromLinearValues()
	{
		static Dictionary<string, object> Tint( params object[] channels ) => new() { ["m_vTintColor"] = channels };
		var world = WorldNode.Read( new()
		{
			["m_sceneObjects"] = new object[] { Tint( 0f, 0f, 0f, 0f ), Tint( 0.25f, 0.5f, 1f, 0.75f ) },
			["m_aggregateSceneObjects"] = new object[]
			{
				new Dictionary<string, object>
				{
					["m_aggregateMeshes"] = new object[] { Tint( 0u, 128u, 255u ), Tint( 0f, 0.5f, 1f ), Tint( 0u, 0u, 0u ) }
				}
			}
		}, "test", default, default );

		Assert.AreEqual( System.Numerics.Vector4.One, world.SceneObjects[0].Tint );
		Assert.AreEqual( new System.Numerics.Vector4( 0.25f, 0.5f, 1f, 0.75f ), world.SceneObjects[1].Tint );
		var meshes = world.Aggregates.Single().Meshes;
		Assert.AreEqual( 0.21586f, meshes[0].Tint.Y, 0.00001f );
		Assert.AreEqual( new System.Numerics.Vector4( 0f, 0.5f, 1f, 1f ), meshes[1].Tint );
		Assert.AreEqual( System.Numerics.Vector4.UnitW, meshes[2].Tint );
	}

	[TestMethod]
	public void AggregateFragmentsKeepTheirIndividualProbeAssignments()
	{
		var world = WorldNode.Read( new()
		{
			["m_aggregateSceneObjects"] = new object[]
			{
				new Dictionary<string, object>
				{
					["m_aggregateMeshes"] = new object[]
					{
						new Dictionary<string, object> { ["m_nLightProbeVolumePrecomputedHandshake"] = 42 },
						new Dictionary<string, object>(),
						new Dictionary<string, object> { ["m_nLightProbeVolumePrecomputedHandshake"] = 17 }
					}
				}
			}
		}, "test", default, default );

		CollectionAssert.AreEqual( new[] { 42, 0, 17 }, world.Aggregates.Single().Meshes.Select( m => m.LightProbeVolume ).ToArray() );
	}

	[TestMethod]
	[DataRow( "m_renderable" )]
	[DataRow( "m_renderableModel" )]
	public void WorldNodesReadBothModelFields( string field )
	{
		var world = WorldNode.Read( new()
		{
			["m_sceneObjects"] = new object[] { new Dictionary<string, object> { [field] = "prop.vmdl" } },
			["m_aggregateSceneObjects"] = new object[] { new Dictionary<string, object> { [field] = "world.vmdl" } }
		}, "test", default, default );

		Assert.AreEqual( "prop.vmdl", world.SceneObjects.Single().Model );
		Assert.AreEqual( "world.vmdl", world.Aggregates.Single().Model );
	}
}
