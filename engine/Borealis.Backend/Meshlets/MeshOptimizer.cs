using Borealis.Source2.Compression;
using System.Runtime.InteropServices;

namespace Borealis.Backend.Meshlets;

/// <summary>Meshlet building and simplification through the engine's meshoptimizer library. Callers must validate inputs because native assertions are disabled.</summary>
internal static unsafe partial class MeshOptimizer
{
	const string LibraryName = MeshoptLibrary.Name;

	/// <summary>A meshlet as meshoptimizer writes it: offsets into its vertex and triangle arrays, and their counts.</summary>
	[StructLayout( LayoutKind.Sequential )]
	public struct Meshlet
	{
		public uint VertexOffset, TriangleOffset, VertexCount, TriangleCount;
	}

	/// <summary>Where to look first for the library; the engine's native folder beside the application otherwise.</summary>
	public static string Directory { get => MeshoptLibrary.Directory; set => MeshoptLibrary.Directory = value; }

	static MeshOptimizer()
	{
		try
		{
			NativeLibrary.SetDllImportResolver( typeof( MeshOptimizer ).Assembly, ( name, _, _ ) => name == LibraryName ? MeshoptLibrary.Load() : IntPtr.Zero );
		}
		catch ( InvalidOperationException )
		{
			// The engine may already have installed its resolver for this assembly.
		}
	}

	/// <summary>Whether the library is there to call.</summary>
	public static bool Available => MeshoptLibrary.Available;

	/// <summary>meshoptimizer's <c>meshopt_Simplify*</c> options.</summary>
	[Flags]
	public enum SimplifyOptions : uint
	{
		None = 0,

		/// <summary>Keep the vertices on the mesh's border where they are: a range that meets another stays joined.</summary>
		LockBorder = 1 << 0,
		Sparse = 1 << 1,
		ErrorAbsolute = 1 << 2,
		Prune = 1 << 3,
		Regularize = 1 << 4,
		Permissive = 1 << 5,
		RegularizeLight = 1 << 6,
	}

	/// <summary>
	/// Size the destination for the original indices because topology or the error limit can leave the returned count above <paramref name="targetIndexCount"/>.
	/// The error limit is relative to the mesh extent unless <see cref="SimplifyOptions.ErrorAbsolute"/> is set.
	/// </summary>
	[LibraryImport( LibraryName, EntryPoint = "meshopt_simplify" )]
	public static partial nuint Simplify( uint* destination, uint* indices, nuint indexCount, float* vertexPositions, nuint vertexCount, nuint vertexPositionsStride,
		nuint targetIndexCount, float targetError, SimplifyOptions options, float* resultError );

	/// <summary><c>meshopt_simplifyWithAttributes</c>: as <see cref="Simplify"/>, with attributes weighed into the error and vertices locked.</summary>
	[LibraryImport( LibraryName, EntryPoint = "meshopt_simplifyWithAttributes" )]
	public static partial nuint SimplifyWithAttributes( uint* destination, uint* indices, nuint indexCount, float* vertexPositions, nuint vertexCount, nuint vertexPositionsStride,
		float* vertexAttributes, nuint vertexAttributesStride, float* attributeWeights, nuint attributeCount, byte* vertexLock, nuint targetIndexCount, float targetError,
		SimplifyOptions options, float* resultError );

	/// <summary><c>meshopt_simplifyScale</c>: the mesh's extent, which relative errors are fractions of.</summary>
	[LibraryImport( LibraryName, EntryPoint = "meshopt_simplifyScale" )]
	public static partial float SimplifyScale( float* vertexPositions, nuint vertexCount, nuint vertexPositionsStride );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_buildMeshletsBound" )]
	public static partial nuint BuildMeshletsBound( nuint indexCount, nuint maxVertices, nuint maxTriangles );

	[LibraryImport( LibraryName, EntryPoint = "meshopt_buildMeshlets" )]
	public static partial nuint BuildMeshlets( Meshlet* meshlets, uint* meshletVertices, byte* meshletTriangles, uint* indices, nuint indexCount,
		float* vertexPositions, nuint vertexCount, nuint vertexPositionsStride, nuint maxVertices, nuint maxTriangles, float coneWeight );
}
