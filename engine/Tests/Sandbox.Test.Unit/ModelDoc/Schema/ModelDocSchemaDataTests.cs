using Sandbox.ModelDoc.Schema;

namespace ModelDocSchemaTests;

/// <summary>Tests the ModelDoc schema data the document layer consumes, and its internal consistency.</summary>
[TestClass]
public class ModelDocSchemaDataTests
{
	private static ModelDocSchema Schema => ModelDocSchemaData.Instance;
	private static ModelDocNodeSchema Root => Schema.Nodes.Single( n => n.BaseClassName == "" );

	[TestMethod]
	public void HasExpectedNodeAndAttributeCounts()
	{
		// Guards the checked-in schema against accidental edits. If native modeldoc_lib gains or loses
		// a class or attribute, update the schema data and these counts together.
		Assert.AreEqual( 162, Schema.Nodes.Count );
		Assert.AreEqual( 239, Schema.Nodes.Sum( n => n.Attributes.Count ) );
	}

	[TestMethod]
	public void RootIsCModelDocNode()
	{
		Assert.AreEqual( "CModelDocNode", Root.ClassName );
		Assert.AreEqual( "Node", Root.SerializedName );
	}

	[TestMethod]
	public void EveryNonRootNodeHasABaseClassThatResolves()
	{
		foreach ( var node in Schema.Nodes )
		{
			if ( node == Root )
				continue;

			Assert.IsTrue( Schema.Nodes.Any( n => n.ClassName == node.BaseClassName ),
				$"Node '{node.ClassName}' declares base class '{node.BaseClassName}', which does not resolve to any schema node." );
		}
	}

	[TestMethod]
	public void BaseChainsAreFiniteAndEndAtTheRoot()
	{
		// Also proves there are no cycles: GetBaseChain would otherwise never terminate.
		foreach ( var node in Schema.Nodes )
		{
			var chain = Schema.GetBaseChain( node.ClassName ).ToList();
			Assert.AreSame( Root, chain[^1], $"Base chain of '{node.ClassName}' does not end at the root." );
			Assert.AreEqual( chain.Select( n => n.ClassName ).Distinct().Count(), chain.Count,
				$"Base chain of '{node.ClassName}' repeats a class - indicates a cycle." );
		}
	}

	[TestMethod]
	public void AttributeKeysAreUniquePerClassOwnTable()
	{
		foreach ( var node in Schema.Nodes )
		{
			var duplicates = node.Attributes
				.GroupBy( a => a.SerializedName )
				.Where( g => g.Count() > 1 )
				.Select( g => g.Key )
				.ToList();

			Assert.AreEqual( 0, duplicates.Count,
				$"Class '{node.ClassName}' declares duplicate attribute key(s) in its own table: {string.Join( ", ", duplicates )}." );
		}
	}

	[TestMethod]
	public void InheritedAttributesIncludeBaseClassKeys()
	{
		// CModelDocAttachment adds "ignore_rotation" itself; "relative_origin" comes from its base
		// CModelDocAttachmentBase -> CModelDocBoneRelativeNode, and "node_name"/"disabled" come all the
		// way from the root CModelDocNode.
		var inherited = Schema.GetInheritedAttributes( "CModelDocAttachment" ).Select( a => a.SerializedName ).ToList();

		CollectionAssert.Contains( inherited, "node_name" );
		CollectionAssert.Contains( inherited, "disabled" );
		CollectionAssert.Contains( inherited, "relative_origin" );
		CollectionAssert.Contains( inherited, "ignore_rotation" );
	}

	[TestMethod]
	public void RootAttributesMatchNativeSource()
	{
		// modeldoc_node.cpp: MODELDOC_NODE_ATTRIBUTE_NO_MEMBER( CUtlString, "node_name", ... SetFlags( NO_UI | NO_AUTO_SERIALIZE | NO_COPY ) )
		var name = Root.Attributes.Single( a => a.SerializedName == "node_name" );
		Assert.AreEqual( ModelDocAttributeKind.NoMember, name.Kind );
		Assert.AreEqual( "CUtlString", name.DataType );
		Assert.AreEqual( "Node Name", name.DisplayName );
		Assert.AreEqual( "", name.DefaultExpression );
		Assert.AreEqual( ModelDocAttributeFlags.NoUi | ModelDocAttributeFlags.NoAutoSerialize | ModelDocAttributeFlags.NoCopy, name.Flags );

		// modeldoc_node.cpp: MODELDOC_NODE_ATTRIBUTE( m_bDisabled, "disabled", ... SetFlags( NO_UI | OMIT_DEFAULT ) ), bool m_bDisabled = false;
		var disabled = Root.Attributes.Single( a => a.SerializedName == "disabled" );
		Assert.AreEqual( ModelDocAttributeKind.Value, disabled.Kind );
		Assert.AreEqual( "false", disabled.DefaultExpression );
		Assert.AreEqual( ModelDocAttributeFlags.NoUi | ModelDocAttributeFlags.OmitDefault, disabled.Flags );
	}

	[TestMethod]
	public void AttachmentAttributeMatchesNativeSource()
	{
		// modeldoc_attachment.cpp: MODELDOC_NODE_ATTRIBUTE( m_bIgnoreRotation, "ignore_rotation", ..., SetDisplayName( "Ignore Rotation" ); )
		var node = Schema.GetByClassName( "CModelDocAttachment" );

		Assert.AreEqual( "Attachment", node.SerializedName );
		Assert.AreEqual( "CModelDocAttachmentBase", node.BaseClassName );
		Assert.IsFalse( node.IsAbstract );

		var attr = node.Attributes.Single();
		Assert.AreEqual( "ignore_rotation", attr.SerializedName );
		Assert.AreEqual( "Ignore Rotation", attr.DisplayName );
		Assert.AreEqual( "false", attr.DefaultExpression );
	}

	[TestMethod]
	public void RangesComeFromTheNativeMinMax()
	{
		// modeldoc_animconstraintboneinput.cpp: "weight" ... SetMinMaxFloat( 0.0f, 1.0f );
		var weight = Schema.GetInheritedAttributes( "CModelDocAnimConstraintBoneInput" ).Single( a => a.SerializedName == "weight" );
		Assert.AreEqual( 0.0, weight.Minimum );
		Assert.AreEqual( 1.0, weight.Maximum );

		Assert.IsNull( Root.Attributes.Single( a => a.SerializedName == "disabled" ).Minimum );
	}

	[TestMethod]
	public void LegacyAnimationIsLeftOut()
	{
		foreach ( var list in ModelDocSchema.LegacyAnimationLists )
			Assert.IsFalse( Schema.TryGetBySerializedName( list, out _ ), $"Legacy animation list '{list}' should have no schema." );

		foreach ( var node in Schema.Nodes )
		{
			Assert.IsFalse( node.ValidParents.Any( ModelDocSchema.LegacyAnimationLists.Contains ),
				$"Node '{node.ClassName}' can still be placed under a legacy animation list." );
		}
	}

	[TestMethod]
	public void CreationBehaviorAndNamespaceAreWithinTheirEnums()
	{
		foreach ( var node in Schema.Nodes )
		{
			Assert.IsTrue( System.Enum.IsDefined( node.CreationBehavior ), $"Node '{node.ClassName}' has an out-of-range CreationBehavior." );
			Assert.IsTrue( System.Enum.IsDefined( node.Namespace ), $"Node '{node.ClassName}' has an out-of-range Namespace." );
		}

		Assert.IsTrue( Schema.Nodes.Any( n => n.CreationBehavior == ModelDocNodeCreationBehavior.Abstract ) );
		Assert.IsTrue( Schema.Nodes.Any( n => n.CreationBehavior == ModelDocNodeCreationBehavior.Standard ) );
	}

	[TestMethod]
	public void HandWrittenTransferClassesAreMarked()
	{
		foreach ( var className in new[] { "CModelDocRoot", "CModelDocSelectionSet", "CModelDocWeightList", "CModelDocLODGroup" } )
			Assert.IsTrue( Schema.GetByClassName( className ).HasCustomTransfer, $"Expected '{className}' to need hand-written transfer." );

		Assert.IsFalse( Root.HasCustomTransfer );
	}
}
