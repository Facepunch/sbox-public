namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>A node of the file's hierarchy and everything its transform is made of.</summary>
sealed class FbxModel
{
	/// <summary>How a node takes its parent's scale.</summary>
	public enum Inherit
	{
		/// <summary>Its axes multiply its parent's, each on its own, so that a rotated child of a squashed node isn't sheared.</summary>
		PerAxis,
		/// <summary>As matrices do.</summary>
		Whole,
		/// <summary>Not at all, though it's as far from its parent as if it did.</summary>
		OnlyPosition,
	}

	/// <summary>What of a node animation can change.</summary>
	/// <param name="Position">Where it is on its parent.</param>
	/// <param name="Rotation">Euler angles, in degrees.</param>
	public readonly record struct Pose( Double3 Position, Double3 Rotation, Double3 Scale );

	/// <summary>Where a node is.</summary>
	/// <param name="Unscaled">Without its own scale, nor what it got from its parent axis by axis.</param>
	/// <param name="Scale">That.</param>
	/// <param name="Passed">The part of it that isn't the node's own.</param>
	public readonly record struct Placement( DoubleMatrix Unscaled, Double3 Scale, Double3 Passed )
	{
		public DoubleMatrix Matrix => Unscaled.Scaled( Scale );
	}

	public FbxObject Object { get; }

	public FbxModel Parent { get; set; }

	public List<FbxModel> Children { get; } = [];

	/// <summary>What the node is for: geometry, or a "NodeAttribute" that says it's a bone, a camera... Null for just a group.</summary>
	public FbxObject Attribute { get; }

	public Pose Rest { get; }

	public RotationOrder Order { get; }

	readonly Double3 rotationOffset, rotationPivot, scalingOffset, scalingPivot;
	readonly DoubleRotation before, after;
	readonly bool hasRotationSpace;
	readonly Inherit inherit;

	/// <summary>Moves only what's on the node, not its children.</summary>
	public DoubleMatrix Geometric { get; }

	/// <summary>The index of the scene's node it is, or -1.</summary>
	public int Index { get; set; } = -1;

	public bool IsMesh => Attribute?.Is( "Geometry", "Mesh" ) == true;

	public bool IsBone => Attribute is { Class: "NodeAttribute", Kind: "LimbNode" or "Limb" or "Root" };

	public bool IsEmpty => Attribute is { Class: "NodeAttribute", Kind: "Null" or "Marker" };

	public FbxModel( FbxObject model )
	{
		Object = model;
		Attribute = model.Sources.FirstOrDefault( x => x.Property is null && IsAttribute( x.Object ) ).Object;
		if ( IsMesh ) Attribute = model.Parts( "Geometry", "Mesh" ).Last();

		var properties = model.Properties;
		Rest = new( properties.Vector( "Lcl Translation" ), properties.Vector( "Lcl Rotation" ), properties.Vector( "Lcl Scaling", Double3.One ) );
		Order = (RotationOrder)Math.Clamp( properties.Integer( "RotationOrder" ), 0, (int)RotationOrder.Spheric );
		rotationOffset = properties.Vector( "RotationOffset" );
		rotationPivot = properties.Vector( "RotationPivot" );
		scalingOffset = properties.Vector( "ScalingOffset" );
		scalingPivot = properties.Vector( "ScalingPivot" );
		hasRotationSpace = properties.Integer( "RotationActive", 1 ) != 0 && properties.Integer( "RotationSpaceForLimitOnly" ) == 0;
		if ( hasRotationSpace )
		{
			before = DoubleRotation.FromEuler( properties.Vector( "PreRotation" ), RotationOrder.XYZ );
			after = DoubleRotation.FromEuler( properties.Vector( "PostRotation" ), RotationOrder.XYZ ).Inverse;
		}
		inherit = properties.Integer( "InheritType" ) switch { 0 => Inherit.PerAxis, 2 => Inherit.OnlyPosition, _ => Inherit.Whole };

		Geometric = DoubleMatrix.From( properties.Vector( "GeometricTranslation" ),
			DoubleRotation.FromEuler( properties.Vector( "GeometricRotation" ), RotationOrder.XYZ ), properties.Vector( "GeometricScaling", Double3.One ) );
	}

	static bool IsAttribute( FbxObject part ) => part.Class switch
	{
		"Geometry" => part.Kind is "Mesh" or "NurbsCurve" or "NurbsSurface" or "Line" or "TrimNurbsSurface" or "Boundary",
		"NodeAttribute" => part.Kind is "LimbNode" or "Limb" or "Root" or "Null" or "Marker" or "Light" or "Camera" or "CameraStereo" or "CameraSwitcher" or "FKEffector" or "IKEffector" or "LodGroup",
		_ => false,
	};

	public Placement Place( Pose pose, in Placement parent, bool isTop )
	{
		var rotation = hasRotationSpace
			? before * DoubleRotation.FromEuler( pose.Rotation, Order ) * after
			: DoubleRotation.FromEuler( pose.Rotation, RotationOrder.XYZ );
		var pivot = scalingPivot + scalingOffset - rotationPivot - pose.Scale * scalingPivot;
		var position = pose.Position + rotationOffset + rotationPivot + rotation * pivot;

		if ( isTop || inherit == Inherit.Whole )
		{
			return new( parent.Matrix * DoubleMatrix.From( position, rotation, Double3.One ), pose.Scale, Double3.One );
		}

		var passed = inherit == Inherit.PerAxis ? parent.Scale : parent.Passed;
		return new( parent.Unscaled * DoubleMatrix.From( position * parent.Scale, rotation, Double3.One ), pose.Scale * passed, passed );
	}
}
