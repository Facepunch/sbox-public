using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace Editor.ModelDoc;

internal static class ModelDocWizards
{
	public static void CreateHitboxes( ModelDocPresenter presenter, Model model, Panel owner, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) )
			return;

		ModelDocBoneSelectDialog.SelectMany( owner, model, "Create Hitboxes", "Create a hitbox for each selected bone.",
			bones => CreateHitboxesForBones( presenter, model, owner, bones ) );
	}

	public static void CreateRagdollParts( ModelDocPresenter presenter, Model model, Panel owner, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) )
			return;

		ModelDocBoneSelectDialog.SelectMany( owner, model, "Create Ragdoll Parts", "Create physics shapes and joints for each selected bone.",
			bones => CreateRagdollPartsForBones( presenter, model, bones, status ) );
	}

	public static void KeepBones( ModelDocPresenter presenter, Model model, bool allBones, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) )
			return;

		var document = presenter.Document;
		var referenced = allBones ? null : GetReferencedBones( document );
		var created = 0;
		var flagged = 0;

		document.ExecuteEdit( allBones ? "Flag All Bones To Keep" : "Flag Used Bones To Keep", doc =>
		{
			var list = FindOrCreateList( document, "BoneMarkupList" );
			var markups = list.Children
				.Where( x => string.Equals( x.ClassName, "BoneMarkup", StringComparison.Ordinal ) )
				.ToDictionary( x => ModelDocKv3Read.String( x, "target_bone" ), x => x, StringComparer.OrdinalIgnoreCase );

			foreach ( var bone in model.Bones.AllBones )
			{
				if ( referenced is not null &&
					!referenced.Contains( bone.Name ) &&
					!EditorUtility.IsBoneUsed( model, bone.Index ) )
					continue;

				if ( markups.TryGetValue( bone.Name, out var existing ) )
				{
					existing.SetMember( "do_not_discard", new Kv3BooleanValue( true ) );
					flagged++;
					continue;
				}

				var markup = document.CreateNode( "BoneMarkup", list );
				markup.SetMember( "target_bone", new Kv3StringValue( bone.Name ) );
				markup.SetMember( "do_not_discard", new Kv3BooleanValue( true ) );
				created++;
			}
		} );

		presenter.NotifyExternalEdit( $"Kept {created + flagged} bones ({created} new, {flagged} updated)." );
	}

	public static void ReparentAttachment( ModelDocPresenter presenter, ModelDocPreview preview, Panel owner, Action<string> status )
	{
		var model = preview.PreviewModel;
		if ( !Ready( presenter, model, status ) )
			return;

		if ( presenter.SelectedNode is not { ClassName: "Attachment" } node )
		{
			status( "Select an attachment to reparent it." );
			return;
		}

		ModelDocBoneSelectDialog.SelectOne( owner, model, "Reparent Attachment To Bone",
			bone =>
			{
				if ( presenter.FindNode( node.Path )?.Value != node.Value )
					return;

				var oldBone = ModelDocKv3Read.String( node, "parent_bone" );
				var hasParent = !string.IsNullOrWhiteSpace( oldBone );
				var oldParent = hasParent ? model.Bones.GetBone( (StringToken)oldBone ) : null;
				var newParent = model.Bones.GetBone( (StringToken)bone );
				if ( newParent is null || (hasParent && oldParent is null) )
				{
					status( "Both attachment bones must exist in the compiled model." );
					return;
				}

				var sceneModel = preview.PreviewSceneModel;
				var oldWorld = oldParent is null
					? sceneModel?.Transform ?? Transform.Zero
					: sceneModel?.GetBoneWorldTransform( oldParent.Index ) ?? GetBindPose( oldParent );
				var newWorld = sceneModel?.GetBoneWorldTransform( newParent.Index ) ?? GetBindPose( newParent );
				var offset = new Transform( ModelDocKv3Read.Vector( node, "relative_origin" ), ReadAngles( node, "relative_angles" ) );
				var local = newWorld.ToLocal( oldWorld.ToWorld( offset ) );
				presenter.Document.ExecuteEdit( "Reparent Attachment", _ =>
				{
					node.SetMember( "parent_bone", new Kv3StringValue( bone ) );
					node.SetMember( "relative_origin", ModelDocKv3Bridge.FromClr( local.Position ) );
					node.SetMember( "relative_angles", ModelDocKv3Bridge.FromClr( local.Rotation.Angles() ) );
				} );
				presenter.NotifyExternalEdit( $"Reparented attachment to {bone}." );
			} );
	}

	public static void FlipJoint( ModelDocPresenter presenter, Model model, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) || !IsJoint( presenter.SelectedNode ) )
		{
			status( "Select a physics joint first." );
			return;
		}

		var node = presenter.SelectedNode;
		var oldParent = ModelDocKv3Read.String( node, "parent_body" );
		var newParent = ModelDocKv3Read.String( node, "child_body" );
		if ( BindPose( model, oldParent ) is not { } parentWorld || BindPose( model, newParent ) is not { } childWorld )
		{
			status( "Both joint bodies must exist in the compiled model." );
			return;
		}

		var anchor = new Transform( ModelDocKv3Read.Vector( node, "anchor_origin" ), ReadAngles( node, "anchor_angles" ) );
		var world = parentWorld.ToWorld( anchor );
		var local = childWorld.ToLocal( world );

		presenter.Document.ExecuteEdit( "Flip Joint", doc =>
		{
			node.SetMember( "parent_body", new Kv3StringValue( newParent ) );
			node.SetMember( "child_body", new Kv3StringValue( oldParent ) );
			node.SetMember( "anchor_origin", ModelDocKv3Bridge.FromClr( local.Position ) );
			node.SetMember( "anchor_angles", ModelDocKv3Bridge.FromClr( local.Rotation.Angles() ) );
		} );

		presenter.NotifyExternalEdit( $"Flipped joint bodies to {newParent} -> {oldParent}." );
	}

	public static void SetJointAnchorToChild( ModelDocPresenter presenter, Model model, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) || !IsJoint( presenter.SelectedNode ) )
		{
			status( "Select a physics joint first." );
			return;
		}

		var node = presenter.SelectedNode;
		if ( BindPose( model, ModelDocKv3Read.String( node, "parent_body" ) ) is not { } parentWorld ||
			BindPose( model, ModelDocKv3Read.String( node, "child_body" ) ) is not { } childWorld )
		{
			status( "Both joint bodies must exist in the compiled model." );
			return;
		}

		var local = parentWorld.ToLocal( childWorld );
		presenter.Document.ExecuteEdit( "Set Joint Anchor To Child", doc =>
		{
			node.SetMember( "anchor_origin", ModelDocKv3Bridge.FromClr( local.Position ) );
			node.SetMember( "anchor_angles", ModelDocKv3Bridge.FromClr( local.Rotation.Angles() ) );
		} );

		presenter.NotifyExternalEdit( "Set joint anchor to the child body." );
	}

	public static void ReparentShape( ModelDocPresenter presenter, Model model, Panel owner, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) )
			return;
		var node = presenter.SelectedNode;
		if ( !ModelDocEditorOperations.CanReparentPhysicsShape( node ) )
		{
			status( "Select a physics shape to reparent it." );
			return;
		}

		ModelDocBoneSelectDialog.SelectOne( owner, model, "Reparent Shape To Bone", bone =>
		{
			if ( presenter.FindNode( node.Path )?.Value != node.Value )
				return;

			var oldBone = ModelDocKv3Read.String( node, "parent_bone" );
			// The native shape compiler uses model space for an unresolved parent bone.
			var oldParent = BindPose( model, oldBone ) ?? Transform.Zero;
			if ( BindPose( model, bone ) is not { } newParent )
			{
				status( "The new parent bone must exist in the compiled model." );
				return;
			}

			try
			{
				ModelDocEditorOperations.ReparentPhysicsShape( presenter.Document, node, bone, oldParent, newParent );
				presenter.NotifyExternalEdit( $"Reparented shape to {bone}." );
			}
			catch ( ModelDocEditException exception )
			{
				status( exception.Message );
			}
		} );
	}

	private static bool IsJoint( ModelDocNode node ) =>
		node is not null && node.ClassName.StartsWith( "PhysicsJoint", StringComparison.Ordinal );

	private static Transform? BindPose( Model model, string boneName )
	{
		if ( string.IsNullOrWhiteSpace( boneName ) )
			return null;

		var bone = model.Bones.GetBone( (StringToken)boneName );
		return bone is null ? null : GetBindPose( bone );
	}

	private static Rotation ReadAngles( ModelDocNode node, string member ) =>
		new Angles( ModelDocKv3Read.Vector( node, member ) ).ToRotation();

	public static void AddMeshesToGroup( ModelDocPresenter presenter, bool bodyGroup, Panel owner, Action<string> status )
	{
		var document = presenter.Document;
		if ( document is null )
		{
			status( "Open a ModelDoc document first." );
			return;
		}

		var selected = presenter.SelectedNode;
		var meshNames = selected is null
			? []
			: selected.SelfAndDescendants()
				.Where( IsMeshNode )
				.Select( x => ModelDocKv3Read.String( x, "name" ) )
				.Where( x => !string.IsNullOrWhiteSpace( x ) )
				.Distinct( StringComparer.OrdinalIgnoreCase )
				.ToArray();

		if ( meshNames.Length == 0 )
		{
			status( "Select named render meshes, or a folder containing them, first." );
			return;
		}

		var targetClasses = bodyGroup
			? new[] { "BodyGroupChoice" }
			: ["LODGroup", "LODGroupAll"];

		var targets = document.RootNode.SelfAndDescendants()
			.Where( x => targetClasses.Contains( x.ClassName, StringComparer.Ordinal ) )
			.ToArray();

		if ( targets.Length == 0 )
		{
			status( bodyGroup
				? "This document has no body group choices to add meshes to."
				: "This document has no LOD groups to add meshes to." );
			return;
		}

		ModelDocDialog.ContextMenu( owner, menu =>
		{
			foreach ( var target in targets )
			{
				var node = target;
				var label = ModelDocKv3Read.String( node, "name" ) is { Length: > 0 } name
					? $"{name} ({node.ClassName})"
					: node.Path;

				menu.AddOption( label, "playlist_add", () =>
				{
					ModelDocEditorOperations.AddNamedReferences( document, node, "meshes", meshNames );
					presenter.Select( node.Path );
					presenter.NotifyExternalEdit( $"Added {meshNames.Length} meshes to {label}." );
				} );
			}
		} );
	}

	public static void ReparentJoint( ModelDocPresenter presenter, Model model, Panel owner, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) || !IsJoint( presenter.SelectedNode ) )
		{
			status( "Select a physics joint first." );
			return;
		}

		var node = presenter.SelectedNode;

		ModelDocBoneSelectDialog.SelectOne( owner, model, "Reparent Joint To Body", bone =>
		{
			var oldParent = ModelDocKv3Read.String( node, "parent_body" );
			if ( BindPose( model, oldParent ) is not { } oldWorld || BindPose( model, bone ) is not { } newWorld )
			{
				status( "Both bodies must exist in the compiled model." );
				return;
			}

			var anchor = new Transform( ModelDocKv3Read.Vector( node, "anchor_origin" ), ReadAngles( node, "anchor_angles" ) );
			var local = newWorld.ToLocal( oldWorld.ToWorld( anchor ) );

			presenter.Document.ExecuteEdit( "Reparent Joint", doc =>
			{
				node.SetMember( "parent_body", new Kv3StringValue( bone ) );
				node.SetMember( "anchor_origin", ModelDocKv3Bridge.FromClr( local.Position ) );
				node.SetMember( "anchor_angles", ModelDocKv3Bridge.FromClr( local.Rotation.Angles() ) );
			} );

			presenter.NotifyExternalEdit( $"Reparented joint to {bone} keeping its anchor." );
		} );
	}

	public static void AlignRevoluteJoint( ModelDocPresenter presenter, Model model, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) )
			return;

		if ( presenter.SelectedNode is not { } node ||
			!node.ClassName.Contains( "Revolute", StringComparison.Ordinal ) )
		{
			status( "Select a revolute physics joint first." );
			return;
		}

		if ( BindPose( model, ModelDocKv3Read.String( node, "parent_body" ) ) is not { } parentWorld ||
			BindPose( model, ModelDocKv3Read.String( node, "child_body" ) ) is not { } childWorld )
		{
			status( "Both joint bodies must exist in the compiled model." );
			return;
		}

		var local = parentWorld.ToLocal( childWorld );
		var angles = local.Rotation.Angles() + new Angles( 0, 90, 90 );

		presenter.Document.ExecuteEdit( "Align Revolute Joint", doc =>
		{
			node.SetMember( "anchor_origin", ModelDocKv3Bridge.FromClr( local.Position ) );
			node.SetMember( "anchor_angles", ModelDocKv3Bridge.FromClr( angles ) );
		} );

		presenter.NotifyExternalEdit( "Aligned the revolute joint down the bone's +X." );
	}

	private static bool IsMeshNode( ModelDocNode node ) =>
		node.ClassName is "RenderMeshFile" or "RenderMesh" or "RenderPrimitiveMesh" or "RenderPrimitiveSphere";

	public static void GroupBreakPieces( ModelDocPresenter presenter, Action<string> status )
	{
		var document = presenter.Document;
		if ( document is null )
		{
			status( "Open a ModelDoc document first." );
			return;
		}

		var selected = presenter.SelectedNode;
		var pieces = selected is null
			? []
			: selected.SelfAndDescendants()
				.Where( x => x.ClassName.StartsWith( "BreakPiece", StringComparison.Ordinal ) && x.Children.Count > 0 )
				.ToArray();

		if ( pieces.Length < 2 )
		{
			status( "Select a folder or list containing at least two break pieces." );
			return;
		}

		var merged = 0;

		document.ExecuteEdit( "Group Simple Break Pieces", doc =>
		{
			var list = FindOrCreateList( doc, "BreakPieceList" );
			var group = doc.CreateNode( "BreakPieceEmbedded", list );
			group.SetMember( "name", new Kv3StringValue( "merged_piece" ) );

			foreach ( var className in new[] { "RenderMeshFile", "PhysicsHullFile" } )
			{
				var sources = pieces
					.SelectMany( x => x.Children )
					.Where( x => string.Equals( x.ClassName, className, StringComparison.Ordinal ) )
					.ToArray();

				if ( sources.Length == 0 )
					continue;

				var filename = ModelDocKv3Read.String( sources[0], "filename" );
				if ( sources.Any( x => !string.Equals( ModelDocKv3Read.String( x, "filename" ), filename, StringComparison.OrdinalIgnoreCase ) ) )
				{
					status( $"Cannot merge {className} nodes that reference different files." );
					continue;
				}

				var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
				foreach ( var source in sources )
				{
					if ( !source.TryGetMember( "import_filter", out var value ) || value is not Kv3ObjectValue filter )
						continue;

					if ( filter.Find( "exception_list" )?.Value is Kv3ArrayValue array )
					{
						foreach ( var entry in array.Values.OfType<Kv3StringValue>() )
							names.Add( entry.Value );
					}
				}

				var node = doc.CreateNode( className, group );
				node.SetMember( "filename", new Kv3StringValue( filename ) );

				var mergedFilter = new Kv3ObjectValue();
				mergedFilter.Members.Add( new Kv3Member( "exclude_by_default", new Kv3BooleanValue( true ) ) );
				mergedFilter.Members.Add( new Kv3Member( "exception_list",
					new Kv3ArrayValue( names.Select( x => (Kv3Value)new Kv3StringValue( x ) ) ) ) );
				node.SetMember( "import_filter", mergedFilter );
				merged++;
			}
		} );

		presenter.NotifyExternalEdit( merged > 0
			? $"Grouped {pieces.Length} break pieces into one piece with {merged} merged sources."
			: "Nothing could be merged from the selected break pieces." );
	}

	public static void AddMorphCombinationShapes( ModelDocPresenter presenter, Model model, Action<string> status )
	{
		if ( !Ready( presenter, model, status ) )
			return;

		var shapes = model.Morphs?.Names ?? [];
		if ( shapes.Length == 0 )
		{
			status( "This model has no morph shapes." );
			return;
		}

		var available = shapes.ToHashSet( StringComparer.OrdinalIgnoreCase );
		var combinations = shapes
			.Where( x => x.Contains( "__", StringComparison.Ordinal ) )
			.Where( x => x.Split( "__", StringSplitOptions.RemoveEmptyEntries ).All( available.Contains ) )
			.Distinct( StringComparer.Ordinal )
			.ToArray();

		if ( combinations.Length == 0 )
		{
			status( "No combination shapes were found on this model." );
			return;
		}

		presenter.Document.ExecuteEdit( "Add Combination Shapes", document =>
		{
			var ruleList = FindOrCreateList( document, "MorphRuleList" );
			var comboList = ruleList.Children
				.FirstOrDefault( x => string.Equals( x.ClassName, "MorphCombinationShapeList", StringComparison.Ordinal ) )
				?? document.CreateNode( "MorphCombinationShapeList", ruleList );

			var existing = comboList.Children
				.Select( x => ModelDocKv3Read.String( x, "shape" ) )
				.ToHashSet( StringComparer.OrdinalIgnoreCase );

			foreach ( var shape in combinations )
			{
				if ( existing.Contains( shape ) )
					continue;

				var node = document.CreateNode( "MorphCombinationShape", comboList );
				node.SetMember( "name", new Kv3StringValue( shape ) );
				node.SetMember( "shape", new Kv3StringValue( shape ) );
			}
		} );

		presenter.NotifyExternalEdit( $"Added {combinations.Length} combination shapes." );
	}

	public static void CreateRagdollFromMapping(
		ModelDocPresenter presenter,
		Model model,
		IReadOnlyList<EditorUtility.SkeletonMapElement> elements,
		Action<string> status )
	{
		if ( !Ready( presenter, model, status ) )
			return;

		var byElement = elements
			.Where( x => !string.IsNullOrWhiteSpace( x.BoneName ) )
			.GroupBy( x => x.ElementId, StringComparer.Ordinal )
			.ToDictionary( x => x.Key, x => x.First().BoneName, StringComparer.Ordinal );

		var shapes = 0;
		var joints = 0;

		presenter.Document.ExecuteEdit( "Create Ragdoll From Mapping", document =>
		{
			var shapeList = FindOrCreateList( document, "PhysicsShapeList" );
			var jointList = FindOrCreateList( document, "PhysicsJointList" );
			var existing = document.RootNode.SelfAndDescendants()
				.Where( x => IsPhysicsShape( x.ClassName ) )
				.Select( x => ModelDocKv3Read.String( x, "parent_bone" ) )
				.ToHashSet( StringComparer.OrdinalIgnoreCase );

			foreach ( var element in elements )
			{
				if ( string.IsNullOrWhiteSpace( element.BoneName ) || existing.Contains( element.BoneName ) )
					continue;

				var bone = model.Bones.GetBone( (StringToken)element.BoneName );
				if ( bone is null )
					continue;

				CreateBoneShape( document, shapeList, element.BoneName, ComputeBoneExtent( bone ), Vector3.Zero );

				existing.Add( element.BoneName );
				shapes++;

				if ( string.IsNullOrWhiteSpace( element.ParentElementId ) ||
					!byElement.TryGetValue( element.ParentElementId, out var parentBoneName ) )
					continue;

				var parentBone = model.Bones.GetBone( (StringToken)parentBoneName );
				if ( parentBone is null )
					continue;

				CreateConicalJoint( document, jointList, parentBoneName, element.BoneName, ComputeJointAnchor( parentBone, bone ) );
				joints++;
			}
		} );

		presenter.NotifyExternalEdit( $"Created {shapes} shapes and {joints} joints from the humanoid mapping." );
	}

	public static void ImportSkeleton( ModelDocPresenter presenter, string sourcePath, Action<string> status )
	{
		if ( presenter.Document is null )
		{
			status( "Open a ModelDoc document first." );
			return;
		}

		var bones = EditorUtility.GetSourceSkeleton( sourcePath );
		if ( bones.Count == 0 )
		{
			status( $"No skeleton found in '{sourcePath}'." );
			return;
		}

		var created = 0;
		var updated = 0;

		presenter.Document.ExecuteEdit( "Import Skeleton", document =>
		{
			var skeleton = FindOrCreateList( document, "Skeleton" );
			var existing = skeleton.SelfAndDescendants()
				.Where( x => string.Equals( x.ClassName, "Bone", StringComparison.Ordinal ) )
				.ToDictionary( x => ModelDocKv3Read.String( x, "name" ), x => x, StringComparer.OrdinalIgnoreCase );

			foreach ( var bone in bones )
			{
				if ( existing.TryGetValue( bone.Name, out var node ) )
				{
					node.SetMember( "origin", ModelDocKv3Bridge.FromClr( bone.Position ) );
					node.SetMember( "angles", ModelDocKv3Bridge.FromClr( bone.Angles ) );
					updated++;
					continue;
				}

				var parent = !string.IsNullOrWhiteSpace( bone.ParentName ) && existing.TryGetValue( bone.ParentName, out var parentNode )
					? parentNode
					: skeleton;

				node = document.CreateNode( "Bone", parent );
				node.SetMember( "name", new Kv3StringValue( bone.Name ) );
				node.SetMember( "origin", ModelDocKv3Bridge.FromClr( bone.Position ) );
				node.SetMember( "angles", ModelDocKv3Bridge.FromClr( bone.Angles ) );
				existing[bone.Name] = node;
				created++;
			}
		} );

		presenter.NotifyExternalEdit( $"Imported skeleton from '{sourcePath}': {created} new bones, {updated} updated." );
	}

	public static void AddBreakPiecesFromMesh( ModelDocPresenter presenter, IReadOnlyList<string> sourcePaths, Action<string> status )
	{
		if ( presenter.Document is null )
		{
			status( "Open a ModelDoc document first." );
			return;
		}

		var pieces = 0;

		presenter.Document.ExecuteEdit( "Add Break Pieces", document =>
		{
			var list = FindOrCreateList( document, "BreakPieceList" );

			foreach ( var path in sourcePaths )
			{
				foreach ( var meshName in EditorUtility.GetSourceMeshNames( path ) )
				{
					var piece = document.CreateNode( "BreakPieceEmbedded", list );
					piece.SetMember( "name", new Kv3StringValue( $"piece_{pieces}" ) );

					var mesh = document.CreateNode( "RenderMeshFile", piece );
					mesh.SetMember( "filename", new Kv3StringValue( path ) );

					var filter = new Kv3ObjectValue();
					filter.Members.Add( new Kv3Member( "exclude_by_default", new Kv3BooleanValue( true ) ) );
					filter.Members.Add( new Kv3Member( "exception_list", new Kv3ArrayValue( [new Kv3StringValue( meshName )] ) ) );
					mesh.SetMember( "import_filter", filter );

					pieces++;
				}
			}
		} );

		if ( pieces == 0 )
		{
			status( "No meshes were found in the selected files." );
			return;
		}

		presenter.NotifyExternalEdit( $"Added {pieces} break pieces." );
	}

	private static void CreateHitboxesForBones(
		ModelDocPresenter presenter,
		Model model,
		Panel owner,
		IReadOnlyList<string> bones )
	{
		var document = presenter.Document;
		var setNames = document.RootNode.Children
			.Where( x => string.Equals( x.ClassName, "HitboxSetList", StringComparison.Ordinal ) )
			.SelectMany( x => x.Children )
			.Where( x => string.Equals( x.ClassName, "HitboxSet", StringComparison.Ordinal ) )
			.Select( x => ModelDocKv3Read.String( x, "name" ) )
			.Where( x => !string.IsNullOrWhiteSpace( x ) )
			.ToArray();

		ModelDocHitboxSetDialog.Show( owner, setNames, setName =>
		{
			if ( string.IsNullOrWhiteSpace( setName ) )
				return;

			document.ExecuteEdit( "Create Hitboxes", doc =>
			{
				var list = FindOrCreateList( document, "HitboxSetList" );
				var set = list.Children.FirstOrDefault( x =>
					string.Equals( x.ClassName, "HitboxSet", StringComparison.Ordinal ) &&
					string.Equals( ModelDocKv3Read.String( x, "name" ), setName, StringComparison.OrdinalIgnoreCase ) );

				if ( set is null )
				{
					set = document.CreateNode( "HitboxSet", list );
					set.SetMember( "name", new Kv3StringValue( setName ) );
				}

				foreach ( var boneName in bones )
				{
					var bounds = ComputeHitboxBounds( model, boneName );
					var hitbox = document.CreateNode( "Hitbox", set );
					hitbox.SetMember( "name", new Kv3StringValue( boneName ) );
					hitbox.SetMember( "parent_bone", new Kv3StringValue( boneName ) );
					hitbox.SetMember( "hitbox_mins", ModelDocKv3Bridge.FromClr( bounds.Mins ) );
					hitbox.SetMember( "hitbox_maxs", ModelDocKv3Bridge.FromClr( bounds.Maxs ) );
				}
			} );

			presenter.NotifyExternalEdit( $"Created {bones.Count} hitboxes in '{setName}'." );
		} );
	}

	private static void CreateRagdollPartsForBones(
		ModelDocPresenter presenter,
		Model model,
		IReadOnlyList<string> bones,
		Action<string> status )
	{
		var document = presenter.Document;
		var selected = new HashSet<string>( bones, StringComparer.OrdinalIgnoreCase );
		var ordered = model.Bones.AllBones
			.Where( x => selected.Contains( x.Name ) )
			.ToArray();

		if ( ordered.Length == 0 )
		{
			status( "None of the selected bones exist in the compiled model." );
			return;
		}

		var shapes = 0;
		var joints = 0;

		document.ExecuteEdit( "Create Ragdoll Parts", d =>
		{
			var shapeList = FindOrCreateList( document, "PhysicsShapeList" );
			var jointList = FindOrCreateList( document, "PhysicsJointList" );
			var existingShapes = document.RootNode.SelfAndDescendants()
				.Where( x => x.TryGetMember( "parent_bone", out var boneMember ) && boneMember is Kv3StringValue && IsPhysicsShape( x.ClassName ) )
				.Select( x => ModelDocKv3Read.String( x, "parent_bone" ) )
				.ToHashSet( StringComparer.OrdinalIgnoreCase );

			foreach ( var bone in ordered )
			{
				if ( existingShapes.Contains( bone.Name ) )
					continue;

				var extent = ComputeBoneExtent( bone );
				CreateBoneShape( document, shapeList, bone.Name, extent, new Vector3( extent.Mins.x, 0, 0 ) );

				shapes++;

				if ( FindSelectedAncestor( bone, selected ) is not { } parentBone )
					continue;

				CreateConicalJoint( document, jointList, parentBone.Name, bone.Name, ComputeJointAnchor( parentBone, bone ) );
				joints++;
			}
		} );

		presenter.NotifyExternalEdit( $"Created {shapes} physics shapes and {joints} joints." );
	}

	private static Transform ComputeJointAnchor( BoneCollection.Bone parent, BoneCollection.Bone child ) =>
		GetBindPose( parent ).ToLocal( GetBindPose( child ) );

	private static void CreateBoneShape( ModelDocDocument document, ModelDocNode list, string boneName, BBox extent, Vector3 sphereCenter )
	{
		var sizeX = extent.Maxs.x - extent.Mins.x;
		if ( sizeX < 1.0f )
		{
			var sphere = document.CreateNode( "PhysicsShapeSphere", list );
			sphere.SetMember( "parent_bone", new Kv3StringValue( boneName ) );
			sphere.SetMember( "center", ModelDocKv3Bridge.FromClr( sphereCenter ) );
			sphere.SetMember( "radius", new Kv3DoubleValue( 1.0 ) );
			return;
		}

		var capsule = document.CreateNode( "PhysicsShapeCapsule", list );
		capsule.SetMember( "parent_bone", new Kv3StringValue( boneName ) );
		capsule.SetMember( "point0", ModelDocKv3Bridge.FromClr( new Vector3( extent.Maxs.x, 0, 0 ) ) );
		capsule.SetMember( "point1", ModelDocKv3Bridge.FromClr( new Vector3( extent.Mins.x, 0, 0 ) ) );
		capsule.SetMember( "radius", new Kv3DoubleValue( sizeX * 0.25f ) );
	}

	private static void CreateConicalJoint( ModelDocDocument document, ModelDocNode list, string parentBody, string childBody, Transform anchor )
	{
		var joint = document.CreateNode( "PhysicsJointConical", list );
		joint.SetMember( "parent_body", new Kv3StringValue( parentBody ) );
		joint.SetMember( "child_body", new Kv3StringValue( childBody ) );
		joint.SetMember( "anchor_origin", ModelDocKv3Bridge.FromClr( anchor.Position ) );
		joint.SetMember( "anchor_angles", ModelDocKv3Bridge.FromClr( anchor.Rotation.Angles() ) );
		joint.SetMember( "friction", new Kv3DoubleValue( 0.1 ) );
		joint.SetMember( "enable_swing_limit", new Kv3BooleanValue( true ) );
		joint.SetMember( "swing_limit", new Kv3DoubleValue( 30.0 ) );
		joint.SetMember( "enable_twist_limit", new Kv3BooleanValue( true ) );
		joint.SetMember( "min_twist_angle", new Kv3DoubleValue( -15.0 ) );
		joint.SetMember( "max_twist_angle", new Kv3DoubleValue( 15.0 ) );
	}

	private static Transform GetBindPose( BoneCollection.Bone bone )
	{
		var transform = bone.LocalTransform;
		for ( var current = bone.Parent; current is not null; current = current.Parent )
			transform = current.LocalTransform.ToWorld( transform );

		return transform;
	}

	private static BBox ComputeHitboxBounds( Model model, string boneName )
	{
		var bounds = new BBox( new Vector3( -0.5f ), new Vector3( 0.5f ) );
		var bone = model.Bones.GetBone( (StringToken)boneName );
		if ( bone is null )
			return bounds;

		foreach ( var child in bone.Children )
		{
			if ( !child.HasChildren )
				continue;

			bounds = bounds.AddPoint( child.LocalTransform.Position );
		}

		if ( EditorUtility.TryGetBoneRenderBounds( model, boneName, out var renderBounds ) )
			bounds = bounds.AddBBox( renderBounds );

		return bounds;
	}

	private static BBox ComputeBoneExtent( BoneCollection.Bone bone )
	{
		var bounds = new BBox( Vector3.Zero, Vector3.Zero );
		foreach ( var child in bone.Children )
			bounds = bounds.AddPoint( child.LocalTransform.Position );

		return bounds;
	}

	private static BoneCollection.Bone FindSelectedAncestor( BoneCollection.Bone bone, HashSet<string> selected )
	{
		for ( var parent = bone.Parent; parent is not null; parent = parent.Parent )
		{
			if ( selected.Contains( parent.Name ) )
				return parent;
		}

		return null;
	}

	private static HashSet<string> GetReferencedBones( ModelDocDocument document )
	{
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var node in document.RootNode.SelfAndDescendants() )
		{
			foreach ( var member in node.Members )
			{
				if ( member.Value is not Kv3StringValue text || string.IsNullOrWhiteSpace( text.Value ) )
					continue;

				if ( member.Name.Contains( "bone", StringComparison.OrdinalIgnoreCase ) )
					names.Add( text.Value );
			}
		}

		return names;
	}

	private static bool IsPhysicsShape( string className ) =>
		className.StartsWith( "PhysicsShape", StringComparison.Ordinal );

	private static ModelDocNode FindOrCreateList( ModelDocDocument document, string className )
	{
		var existing = document.RootNode.Children
			.FirstOrDefault( x => string.Equals( x.ClassName, className, StringComparison.Ordinal ) );

		return existing ?? document.CreateNode( className, document.RootNode );
	}

	private static bool Ready( ModelDocPresenter presenter, Model model, Action<string> status )
	{
		if ( presenter.Document is null )
		{
			status( "Open a ModelDoc document first." );
			return false;
		}

		if ( model is null || model.IsError || model.BoneCount == 0 )
		{
			status( "This wizard needs a compiled model with a skeleton." );
			return false;
		}

		return true;
	}
}
