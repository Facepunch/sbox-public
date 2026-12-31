namespace Sandbox.AssetCompiler.Meshes;

/// <summary>A render mesh as the engine loads it: the blocks a compiled model has for it.</summary>
sealed class CompiledMesh
{
	readonly List<string> hitboxBones = [];

	/// <summary>The contents of the MDAT block: its draws, skeleton, attachments and hitboxes.</summary>
	public Kv3Value Data { get; }

	/// <summary>The contents of the MBUF block: its vertex and index buffers.</summary>
	public byte[] Buffers { get; }

	/// <summary>What the MRPH block has, or null when it has no morph targets that anything moves.</summary>
	public CompiledMorphs Morphs { get; internal init; }

	/// <summary>Each draw's material.</summary>
	public IReadOnlyList<string> Materials { get; }

	/// <summary>Vertices in all. Draws can share them.</summary>
	public int VertexCount { get; }

	public int TriangleCount { get; }

	/// <summary>Nothing of it is drawn, though it can have attachments and hitboxes.</summary>
	public bool IsEmpty => TriangleCount == 0;

	/// <summary>The bones it's drawn with, by name.</summary>
	public IReadOnlyList<string> Bones { get; }

	/// <summary>The same bones, each with the one it's on ("" for none) and how far from it the furthest thing it moves is.</summary>
	internal IReadOnlyList<(string Name, string Parent, float Reach)> Skeleton { get; }

	/// <summary>The bone each hitbox is on. They're numbered over all of its sets.</summary>
	internal IReadOnlyList<string> HitboxBones => hitboxBones;

	internal CompiledMesh( MeshDescription description, MeshSkeleton skeleton, MeshBuffers buffers )
	{
		Buffers = buffers.ToBlock();
		Materials = [.. buffers.Draws.Select( x => x.Material )];
		VertexCount = buffers.VertexCount;
		TriangleCount = buffers.Draws.Sum( x => x.Count / 3 );
		Bones = [.. skeleton.Bones.Select( x => x.Name )];
		Skeleton = [.. skeleton.Bones.Select( x => (x.Name, x.Parent, Math.Max( x.Reach, 0 )) )];
		Data = new Kv3ObjectValue( [] )
		{
			{ "_class", "CRenderMesh" },
			{ "m_sceneObjects", new Kv3ArrayValue( buffers.Draws.Count > 0 ? [SceneObject( buffers )] : [] ) },
			{ "m_constraints", new Kv3ArrayValue( [] ) },
			{ "m_skeleton", new Kv3ObjectValue( [] )
			{
				{ "m_bones", Kv3Format.List( skeleton.Bones, Bone ) },
				{ "m_boneParents", new Kv3ArrayValue( [] ) },
				{ "m_nBoneWeightCount", skeleton.Influences },
			} },
			{ "traceDataAllocated", 0 },
			{ "m_attachments", Kv3Format.List( description.Attachments.DistinctBy( x => x.Name, StringComparer.OrdinalIgnoreCase ), x => Named( x.Name, Attachment( x ) ) ) },
			{ "m_hitboxsets", Kv3Format.List( HitboxSets( description ), x => Named( x.Name, HitboxSet( x ) ) ) },
			{ "m_morphSet", Kv3NullValue.Instance },
		};
	}

	static Kv3Value Named( string name, Kv3Value value ) => new Kv3ObjectValue( [] ) { { "key", name }, { "value", value } };

	static Kv3Value SceneObject( MeshBuffers buffers )
	{
		var culled = buffers.Draws.FindAll( x => x.Culling is not null );
		return new Kv3ObjectValue( [] )
		{
			{ "m_vMinBounds", Kv3Format.Vector( buffers.Min ) },
			{ "m_vMaxBounds", Kv3Format.Vector( buffers.Max ) },
			{ "m_drawCalls", Kv3Format.List( buffers.Draws, x => Draw( x, buffers.VertexCountOf( x ), culled.IndexOf( x ) ) ) },
			{ "m_drawCullData", Kv3Format.List( culled, x => Culling( x.Culling.Value ) ) },
			{ "m_vTintColor", Kv3Format.Vector( Vector4.Zero ) },
		};
	}

	static Kv3Value Culling( DrawCulling culling ) => new Kv3ObjectValue( [] )
	{
		{ "m_vConeApex", Kv3Format.Vector( culling.Apex ) },
		{ "m_ConeAxis", new Kv3ArrayValue( [culling.Axis.X, culling.Axis.Y, culling.Axis.Z] ) },
		{ "m_ConeCutoff", culling.Cutoff },
	};

	static Kv3Value Draw( MeshDraw draw, int vertices, int culling )
	{
		var data = new Kv3ObjectValue( [] )
		{
			{ "m_nPrimitiveType", "RENDER_PRIM_TRIANGLES" },
			{ "m_nBaseVertex", 0 },
			{ "m_nVertexCount", vertices },
			{ "m_nStartIndex", draw.Start },
			{ "m_nIndexCount", draw.Count },
			{ "m_nStartInstance", 0 },
			{ "m_nInstanceCount", 0 },
			{ "m_flUvDensity", draw.TexCoordDensity },
			{ "m_vTintColor", Kv3Format.Vector( Vector3.One ) },
			{ "m_CullDataIndex", culling },
			{ "m_nMeshID", 0 },
			{ "m_indexBuffer", Binding( draw.Buffer ) },
			{ "m_material", Kv3Format.Resource( draw.Material ) },
			{ "m_vertexBuffers", new Kv3ArrayValue( [Binding( draw.Buffer )] ) },
		};
		if ( draw.Layout.HasPackedFrame ) data.Add( "m_bUseCompressedNormalTangent", true );
		if ( !draw.Layout.IsMatched ) data.Add( "m_bIsNotMatchedToMaterial", true );
		if ( draw.Layout.Has( "PerVertexLighting" ) ) data.Add( "m_bHasBakedLightingFromVertexStream", true );
		if ( draw.Layout.Has( "LightmapUV" ) ) data.Add( "m_bHasBakedLightingFromLightMap", true );
		if ( culling >= 0 ) data.Add( "m_bHasCullingData", true );
		return data;
	}

	static Kv3Value Binding( int buffer ) => new Kv3ObjectValue( [] ) { { "m_hBuffer", buffer }, { "m_nBindOffsetBytes", 0 } };

	static Kv3Value Bone( MeshSkeleton.Bone bone ) => new Kv3ObjectValue( [] )
	{
		{ "m_boneName", bone.Name },
		{ "m_parentName", bone.Parent },
		{ "m_invBindPose", Kv3Format.List( bone.InverseBind.SelectMany( x => new[] { x.x, x.y, x.z, x.w } ), x => x ) },
		{ "m_bbox", new Kv3ObjectValue( [] )
		{
			{ "m_vecCenter", Kv3Format.Vector( bone.MovesAnything ? (bone.Min + bone.Max) * 0.5f : Vector3.Zero ) },
			{ "m_vecSize", Kv3Format.Vector( bone.MovesAnything ? (bone.Max - bone.Min) * 0.5f : Vector3.Zero ) },
		} },
		{ "m_flSphereRadius", Math.Max( bone.Reach, 0 ) },
	};

	const int MaxInfluences = 3;

	/// <summary>Has room for the most influences there can be, whether it has them or not.</summary>
	static Kv3Value Attachment( MeshAttachment attachment )
	{
		var influences = attachment.Influences.Take( MaxInfluences ).ToArray();
		var all = influences.Concat( Enumerable.Repeat( new MeshAttachmentInfluence( "", Transform.Zero, 0 ), MaxInfluences - influences.Length ) ).ToArray();
		return new Kv3ObjectValue( [] )
		{
			{ "m_name", attachment.Name },
			{ "m_influenceNames", Kv3Format.List( all, x => x.Bone ) },
			{ "m_vInfluenceOffsets", Kv3Format.List( all, x => Kv3Format.Vector( x.Local.Position ) ) },
			{ "m_vInfluenceRotations", Kv3Format.List( all, x => Kv3Format.Quaternion( x.Local.Rotation ) ) },
			{ "m_influenceWeights", Kv3Format.List( all, x => x.Weight ) },
			{ "m_bInfluenceRootTransform", Kv3Format.List( all, x => x.IsRoot ) },
			{ "m_nInfluences", influences.Length },
			{ "m_bIgnoreRotation", attachment.IgnoreRotation },
		};
	}

	static IEnumerable<MeshHitboxSet> HitboxSets( MeshDescription description ) => description.HitboxSets.DistinctBy( x => x.Name, StringComparer.OrdinalIgnoreCase );

	Kv3Value HitboxSet( MeshHitboxSet set ) => new Kv3ObjectValue( [] )
	{
		{ "m_name", set.Name },
		{ "m_nNameHash", new StringToken( set.Name ).Value },
		{ "m_HitBoxes", Kv3Format.List( set.Hitboxes, Hitbox ) },
		{ "m_SourceFilename", "" },
	};

	const int MaxTags = 16;

	Kv3Value Hitbox( MeshHitbox hitbox )
	{
		var tags = hitbox.Tags.Select( x => new StringToken( x ).Value ).Distinct().Take( MaxTags ).ToArray();
		hitboxBones.Add( hitbox.Bone );
		return new Kv3ObjectValue( [] )
		{
			{ "m_vMinBounds", Kv3Format.Vector( hitbox.Min ) },
			{ "m_vMaxBounds", Kv3Format.Vector( hitbox.Max ) },
			{ "m_name", hitbox.Name },
			{ "m_sSurfaceProperty", hitbox.Surface },
			{ "m_sBoneName", hitbox.Bone },
			{ "m_flShapeRadius", hitbox.Radius },
			{ "m_nBoneNameHash", new StringToken( hitbox.Bone ).Value },
			{ "m_cRenderColor", new Kv3ArrayValue( [(int)hitbox.Color.r, (int)hitbox.Color.g, (int)hitbox.Color.b, (int)hitbox.Color.a] ) },
			{ "m_nHitBoxIndex", hitboxBones.Count - 1 },
			{ "m_nShapeType", (int)hitbox.Shape },
			{ "m_bTranslationOnly", hitbox.TranslationOnly },
			{ "m_bVisible", false },
			{ "m_bSelected", false },
			{ "m_nHitboxTags", Kv3Format.List( tags.Concat( new uint[MaxTags - tags.Length] ), x => x ) },
			{ "m_HitboxTags", Kv3Format.List( hitbox.Tags, x => x ) },
			{ "m_HullPoints", new Kv3ArrayValue( [] ) },
		};
	}
}
