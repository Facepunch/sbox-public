using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary>
/// GPU-driven index pages (docs/reference/borealis-gpu-driven.md, "Generated LODs"): meshes' indices fill a page from its
/// start and generated levels from its end, and a page keeps free only the room for the levels its meshes' ranges may get.
/// </summary>
[TestClass]
public class IndexPageTests : GpuTest
{
	[TestMethod]
	public void PagesKeepRoomOnlyForLevelCandidatesAndFillLevelsFromTheEnd()
	{
		using var tables = new GpuDrivenTables( Device ) { LevelRoom = 0.5f, SmallFirstPages = false };

		// A mesh whose ranges may all get levels keeps half its indices again free; one with none keeps nothing
		var (_, slot, first) = tables.AddIndices( new byte[64 << 10], IndexFormat.UInt16, rangeBytes: 64 << 10 );
		Assert.AreEqual( 0u, first );
		Assert.AreEqual( (32L << 10, 0L), tables.LevelBytes, "room for the candidate's levels, none used" );
		var (_, sameSlot, second) = tables.AddIndices( new byte[16 << 10], IndexFormat.UInt16 );
		Assert.AreEqual( slot, sameSlot );
		Assert.AreEqual( (uint)(32 << 10), second, "after the first mesh's indices: the room isn't between them" );
		Assert.AreEqual( 32L << 10, tables.LevelBytes.Room );

		// The page is no bigger than a page: levels go at its end, the first right at it, each below the last, taking the room
		Assert.IsTrue( tables.TryAddLevelIndices( slot, IndexFormat.UInt16, 1000, out _, out var level ) );
		Assert.AreEqual( (uint)((GpuDrivenTables.IndexPageSize - 1008) / 2), level );
		Assert.IsTrue( tables.TryAddLevelIndices( slot, IndexFormat.UInt16, 2000, out _, out var next ) );
		Assert.AreEqual( level - 2000 / 2, next );
		Assert.AreEqual( ((32L << 10) - 3008, 3008L), tables.LevelBytes );

		// A mesh that would cut into the room left goes in a new page; one that fits doesn't
		var free = GpuDrivenTables.IndexPageSize - (80 << 10) - 3008 - ((32 << 10) - 3008);
		var (_, fits, _) = tables.AddIndices( new byte[free], IndexFormat.UInt16 );
		Assert.AreEqual( slot, fits, "exactly the space between meshes and the room kept" );
		var (_, other, otherFirst) = tables.AddIndices( new byte[16], IndexFormat.UInt16 );
		Assert.AreNotEqual( slot, other );
		Assert.AreEqual( 0u, otherFirst );

		// The full page's room is still there for its levels
		Assert.IsTrue( tables.TryAddLevelIndices( slot, IndexFormat.UInt16, (32 << 10) - 3008, out _, out _ ) );
		Assert.IsFalse( tables.TryAddLevelIndices( slot, IndexFormat.UInt16, 16, out _, out _ ), "and then it's full" );
		Device.WaitIdle();
	}

	/// <summary>
	/// The census of an index page shared by two meshes of unaligned sizes, with a generated level at its far end: once one
	/// mesh goes, its aligned bytes are a hole in a page still held, the level's bytes are levels and not a hole, and the dead
	/// share is the hole over the page's filled mesh bytes.
	/// </summary>
	[TestMethod]
	public void CensusCountsAnIndexPagesHoleExactly()
	{
		using var tables = new GpuDrivenTables( Device ) { LevelRoom = 1f, SmallFirstPages = false };
		var (_, slot, _) = tables.AddIndices( new byte[1000], IndexFormat.UInt16, rangeBytes: 1000 );
		var (_, other, _) = tables.AddIndices( new byte[3002], IndexFormat.UInt16 );
		Assert.AreEqual( slot, other );
		Assert.IsTrue( tables.TryAddLevelIndices( slot, IndexFormat.UInt16, 600, out _, out _ ) );

		tables.ReleaseRange( slot, 1000 );
		tables.FreeEmptyPages();
		var census = tables.Census();
		Assert.AreEqual( 1, census.Pages );
		Assert.AreEqual( 1008L, census.IndexHoleBytes, "the mesh's bytes, aligned to 16" );
		Assert.AreEqual( 0L, census.VertexHoleBytes );
		Assert.AreEqual( 1008L, census.HeldHoleBytes );
		Assert.AreEqual( 608L, census.LevelBytes, "the level, aligned, from the page's end" );
		Assert.AreEqual( 1008L + 3008, census.UsedBytes );
		Assert.AreEqual( 3008L, census.LiveBytes );
		Assert.AreEqual( 1, census.PagesWithHoles );
		Assert.AreEqual( 1008.0 / (1008 + 3008), census.WorstHoleFraction, 1e-9 );
		Assert.AreEqual( (long)GpuDrivenTables.IndexPageSize, census.WorstHolePageBytes );
		Assert.AreEqual( 0, census.EmptyPages );
	}

	/// <summary>
	/// A page whose first mesh had no indices holds nothing yet but is the one being filled: it isn't counted as waiting to be
	/// freed, and freeing empty pages leaves it.
	/// </summary>
	[TestMethod]
	public void AnEmptyFillPageIsntWaitingToBeFreed()
	{
		using var tables = new GpuDrivenTables( Device ) { SmallFirstPages = false };
		tables.AddIndices( ReadOnlySpan<byte>.Empty, IndexFormat.UInt32 );
		Assert.AreEqual( 0, tables.Census().EmptyPages );
		tables.FreeEmptyPages();
		Assert.AreEqual( 0, tables.PagesFreed );
		Assert.AreEqual( 1, tables.Census().Pages );
		Assert.AreEqual( 0, tables.Census().EmptyPages );
	}
}
