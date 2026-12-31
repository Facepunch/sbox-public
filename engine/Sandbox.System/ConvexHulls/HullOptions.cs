namespace Sandbox.ConvexHulls;

/// <summary>How a hull gets simpler than the points it's made from.</summary>
enum HullSimplification
{
	/// <summary>Simplifies the surface as a mesh by the error that makes, then merges faces that are nearly flat.</summary>
	Quadric,

	/// <summary>Takes away vertices, the ones that change the outline the least first. Never bigger than the original.</summary>
	RemoveVertices,

	/// <summary>Keeps every point that's on the hull.</summary>
	None,

	/// <summary>Merges faces with their neighbours, so it's never much smaller than the original.</summary>
	MergeFaces
}

sealed record HullOptions
{
	/// <summary>The most faces, half edges or vertices a hull can have in the engine, whose indices are bytes.</summary>
	public const int EngineLimit = 256;

	public static HullOptions Exact { get; } = new() { Simplification = HullSimplification.None };

	public HullSimplification Simplification { get; init; } = HullSimplification.Quadric;

	/// <summary>Faces with a smaller angle between them become one, in degrees.</summary>
	public float FaceMergeAngle { get; init; } = 5;

	/// <summary>How far the surface may move to make the hull simpler than it has to be, in inches.</summary>
	public float Precision { get; init; }

	/// <summary>Fewer than 4 means as many as the engine can have.</summary>
	public int MaxFaces { get; init; }

	/// <summary>Fewer than 4 means as many as the engine can have.</summary>
	public int MaxVertices { get; init; }

	/// <summary>Both sides of an edge count. Fewer than 4 means as many as the engine can have.</summary>
	public int MaxHalfEdges { get; init; }

	internal int FaceLimit => Limit( MaxFaces );
	internal int VertexLimit => Limit( MaxVertices );
	internal int HalfEdgeLimit => Limit( MaxHalfEdges );

	static int Limit( int value ) => value is >= 4 and < EngineLimit ? value : EngineLimit;
}
