using System.Collections.Generic;
using System.Linq;
using Sandbox;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace ModelDocEditingTests;

[TestClass]
public class ModelDocAnimationExportTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	private static readonly ModelDocAnimationExport.SourceBone[] Bones =
	[
		new( "root", "" ),
		new( "spine", "root" ),
		new( "arm", "spine" ),
		new( "hand", "arm" ),
	];

	[TestMethod]
	public void SkeletonTakesMeshScaleAndExportsWeightListsAsMasks()
	{
		var nodes = Nodes( """
			{ _class = "RenderMeshList" children = [ { _class = "RenderMeshFile" filename = "body.fbx" import_scale = 2.0 } ] },
			{ _class = "ModelModifierList" children = [ { _class = "ModelModifier_ScaleAndMirror" scale = 0.5 } ] },
			{ _class = "WeightListList" children = [ { _class = "WeightList" name = "upper" default_weight = 0.0 weights = [ { bone = "arm" weight = 1.0 } ] } ] },
			""" );

		string loaded = null;
		var result = ModelDocAnimationExport.CreateSkeleton( nodes, source => { loaded = source; return Bones; } );

		Assert.IsNull( result.Error );
		Assert.IsFalse( result.LosesModifiers );
		Assert.AreEqual( "body.fbx", loaded );

		var root = (Kv3ObjectValue)result.Document.Root;
		Assert.AreEqual( "body.fbx", String( root, "m_sourceFilename" ) );
		Assert.AreEqual( 1.0, ((Kv3DoubleValue)Member( root, "m_flGlobalScale" )).Value, 1e-6 );

		var mask = (Kv3ObjectValue)((Kv3ArrayValue)Member( root, "m_boneMaskSetDefinitions" )).Values.Single();
		Assert.AreEqual( "upper", String( mask, "m_ID" ) );
		var weights = (Kv3ArrayValue)Member( (Kv3ObjectValue)Member( mask, "m_primaryWeightList" ), "m_weights" );
		CollectionAssert.AreEqual( new[] { 0.0, 0.0, 1.0, 1.0 }, weights.Values.Cast<Kv3DoubleValue>().Select( x => x.Value ).ToArray() );
	}

	[TestMethod]
	public void SkeletonPrefersSkeletonFileAndFlagsMirroring()
	{
		var nodes = Nodes( """
			{ _class = "RenderMeshList" children = [ { _class = "RenderMeshFile" filename = "body.fbx" } ] },
			{ _class = "Skeleton" children = [ { _class = "SkeletonFile" filename = "rig.fbx" import_scale = 1.0 } ] },
			{ _class = "ModelModifierList" children = [ { _class = "ModelModifier_ScaleAndMirror" scale = 1.0 mirror_x = true } ] },
			""" );

		var result = ModelDocAnimationExport.CreateSkeleton( nodes, _ => Bones );

		Assert.IsTrue( result.LosesModifiers );
		Assert.AreEqual( "rig.fbx", String( (Kv3ObjectValue)result.Document.Root, "m_sourceFilename" ) );
	}

	[TestMethod]
	public void SkeletonNeedsSourceFileAndNamedWeightLists()
	{
		Assert.IsNotNull( ModelDocAnimationExport.CreateSkeleton( Nodes( "" ), _ => Bones ).Error );

		var unnamed = Nodes( """
			{ _class = "RenderMeshList" children = [ { _class = "RenderMeshFile" filename = "body.fbx" } ] },
			{ _class = "WeightListList" children = [ { _class = "WeightList" } ] },
			""" );
		Assert.IsNotNull( ModelDocAnimationExport.CreateSkeleton( unnamed, _ => Bones ).Error );
	}

	[TestMethod]
	public void ClipCarriesAdditiveAlignmentMotionAndEvents()
	{
		var nodes = Nodes( """
			{
				_class = "AnimationList"
				default_root_bone_name = "root"
				children =
				[
					{ _class = "AnimFile" name = "ref" source_filename = "ref.fbx" take = 1 start_frame = 2 end_frame = 3 },
					{
						_class = "AnimFile"
						name = "walk"
						source_filename = "walk.fbx"
						start_frame = 0
						end_frame = 30
						children =
						[
							{ _class = "AnimSubtract" anim_name = "ref" frame = 4 },
							{ _class = "AnimAlign" align_to_anim = "ref" bone = "root" align_tx = true },
							{ _class = "ExtractMotion" extract_tx = true motion_type = "Specified" motion_samples = [ 10, 5 ] },
							{ _class = "AnimEvent" event_class = "AE_FOOTSTEP" event_frame = 7 event_keys = { foot = "left" } },
							{ _class = "AnimLinearDelta" },
						]
					},
				]
			},
			""" );

		var warnings = new List<string>();
		var walk = ModelDocAnimationExport.GetAnimations( nodes ).Single( x => String( x.Value, "name" ) == "walk" );
		var clip = (Kv3ObjectValue)ModelDocAnimationExport.CreateClip( nodes, walk, "models/walker.skel", warnings ).Root;

		Assert.AreEqual( "models/walker.skel", String( clip, "m_animationSkeletonName" ) );
		Assert.AreEqual( "RelativeToClip", String( clip, "m_additiveType" ) );
		Assert.AreEqual( "ref.fbx", String( clip, "m_additiveBaseFilename" ) );
		Assert.AreEqual( 1L, ((Kv3IntValue)Member( clip, "m_nAdditiveBaseTake" )).Value );
		Assert.AreEqual( 4L, ((Kv3IntValue)Member( clip, "m_nAdditiveBaseFrameIdx" )).Value );
		Assert.AreEqual( "ref.fbx", String( clip, "m_alignToClipFilename" ) );
		Assert.IsTrue( ((Kv3BooleanValue)Member( clip, "m_bAlignTX" )).Value );
		Assert.AreEqual( "root", String( clip, "m_motionExtractionBone" ) );
		Assert.AreEqual( "Specified", String( clip, "m_motionExtractionType" ) );
		CollectionAssert.AreEqual( new[] { 5L, 10L },
			((Kv3ArrayValue)Member( clip, "m_motionExtractionFrames" )).Values.Cast<Kv3IntValue>().Select( x => x.Value ).ToArray() );

		var track = (Kv3ObjectValue)((Kv3ArrayValue)Member( clip, "m_eventTracks" )).Values.Single();
		var footstep = (Kv3ObjectValue)((Kv3ArrayValue)Member( track, "m_events" )).Values.Single();
		Assert.AreEqual( "AE_FOOTSTEP", String( footstep, "m_name" ) );
		Assert.AreEqual( "left", String( (Kv3ObjectValue)Member( footstep, "m_eventData" ), "foot" ) );

		Assert.AreEqual( 1, warnings.Count, string.Join( "\n", warnings ) );
		StringAssert.Contains( warnings[0], "linear delta" );
	}

	private static IReadOnlyList<ModelDocNode> Nodes( string children )
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{ rootNode = { _class = "RootNode" children = [ {{children}} ] } }
			""" );

		var nodes = new List<ModelDocNode>();
		void Visit( ModelDocNode node )
		{
			nodes.Add( node );
			foreach ( var child in node.Children )
				Visit( child );
		}

		Visit( document.RootNode );
		return nodes;
	}

	private static Kv3Value Member( Kv3ObjectValue value, string name ) =>
		value.Members.Single( x => x.Name == name ).Value;

	private static string String( Kv3ObjectValue value, string name ) =>
		((Kv3StringValue)Member( value, name )).Value;
}
