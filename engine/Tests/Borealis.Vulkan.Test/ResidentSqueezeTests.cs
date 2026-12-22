using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

/// <summary>
/// The resident cull's squeeze dispatch (<c>borealis_resident_cull_cs</c> with <see cref="ResidentCullConstants.Squeeze"/>):
/// each multi-draw's commands with no instances are dropped and the rest moved down in order, a block of 64 at a time,
/// reading and overwriting the same buffer.
/// </summary>
[TestClass]
public class ResidentSqueezeTests : GpuTest
{
	const int CommandWords = 5;
	const int TableAt = 16, RunsAt = 256, CommandsAt = 1024;

	/// <summary>
	/// Multi-draws with holes across 64-command blocks squeeze to what a CPU compaction gives: kept commands in order at
	/// the front, the count lowered to them, every other word of the buffer as it was. Runs of 150 commands with scattered
	/// holes and an empty middle block, exactly 64 with an empty first half, 65 with only the last kept (moved across the
	/// block boundary), none, 130 all kept, and a long run keeping only the ends of each mask word.
	/// </summary>
	[TestMethod]
	public void SqueezeMatchesACpuCompaction()
	{
		using var backend = new BackendDevice( Device );
		var shader = backend.ResidentCullShader;
		if ( shader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );

		(int First, int Count, Func<int, bool> Keep)[] runs =
		[
			(0, 150, i => i is < 64 or >= 128 && (i * 7) % 5 != 0 && i % 9 != 4),
			(160, 64, i => i >= 32),
			(240, 65, i => i == 64),
			(320, 0, i => true),
			(330, 130, i => true),
			(480, 4097, i => (i & 31) is 0 or 31),
		];

		var words = new uint[(CommandsAt + (runs[^1].First + runs[^1].Count) * CommandWords * 4) / 4];
		for ( int r = 0; r < runs.Length; r++ )
		{
			words[TableAt / 4 + r * 2] = (uint)(RunsAt + r * MultiDraw.Size);
			words[TableAt / 4 + r * 2 + 1] = CommandsAt;
			words[(RunsAt + r * MultiDraw.Size + MultiDraw.FirstSlotOffset) / 4] = (uint)runs[r].First;
			words[(RunsAt + r * MultiDraw.Size + MultiDraw.CountOffset) / 4] = (uint)runs[r].Count;
			for ( int i = 0; i < runs[r].Count; i++ )
			{
				var slot = runs[r].First + i;
				var at = CommandsAt / 4 + slot * CommandWords;
				words[at] = (uint)(slot * 3 + 1);
				words[at + 1] = runs[r].Keep( i ) ? (uint)(slot % 4 + 1) : 0;
				words[at + 2] = (uint)(slot * 11);
				words[at + 3] = (uint)slot;
				words[at + 4] = (uint)(slot * 13 + 5);
			}
		}

		// What the squeeze leaves: each run's kept commands from its first slot, in order, and its count; the rest unchanged
		var expected = (uint[])words.Clone();
		for ( int r = 0; r < runs.Length; r++ )
		{
			var kept = 0;
			for ( int i = 0; i < runs[r].Count; i++ )
			{
				var from = CommandsAt / 4 + (runs[r].First + i) * CommandWords;
				if ( words[from + 1] == 0 ) continue;
				var to = CommandsAt / 4 + (runs[r].First + kept) * CommandWords;
				for ( int w = 0; w < CommandWords; w++ ) expected[to + w] = words[from + w];
				kept++;
			}

			expected[(RunsAt + r * MultiDraw.Size + MultiDraw.CountOffset) / 4] = (uint)kept;
		}

		var bytes = words.Length * 4;
		var frame = Device.CreateBuffer( new BufferInfo { Size = bytes, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Squeezed" } );
		var readback = Device.CreateBuffer( new BufferInfo { Size = bytes, Memory = MemoryLocation.Readback, Name = "Squeezed readback" } );
		Device.WriteBuffer<uint>( frame, words );

		var constants = new byte[Marshal.SizeOf<ResidentCullConstants>()];
		MemoryMarshal.Write( constants, new ResidentCullConstants { Squeeze = TableAt, SqueezeRuns = (uint)runs.Length, Merge = 1 } );
		var attributes = new ShaderAttributes();
		attributes.Set( "BorealisCullFrame", frame );
		attributes.SetData( "BorealisResidentCull_t", constants );

		using var drawer = new ShaderDrawer( backend );
		var list = Device.BeginCommandList( QueueType.Graphics, "Squeeze" );
		var context = new GraphicsContext( Device, drawer, list );
		Assert.IsTrue( context.Dispatch( shader, attributes, runs.Length * 64, 1, 1 ), "the squeeze ran" );
		context.CopyToReadback( frame, 0, readback, bytes );
		context.Finish();
		Device.Wait( Device.Submit( list ) );

		var read = MemoryMarshal.Cast<byte, uint>( Device.Map( readback )[..bytes] ).ToArray();
		for ( int r = 0; r < runs.Length; r++ )
			Assert.AreEqual( expected[(RunsAt + r * MultiDraw.Size + MultiDraw.CountOffset) / 4], read[(RunsAt + r * MultiDraw.Size + MultiDraw.CountOffset) / 4], $"run {r}'s count" );
		for ( int i = 0; i < words.Length; i++ )
			Assert.AreEqual( expected[i], read[i], $"word {i} (command slot {(i * 4 - CommandsAt) / (CommandWords * 4)})" );

		context.Release();
		Device.Destroy( readback );
		Device.Destroy( frame );
	}
}
