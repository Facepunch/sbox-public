using System.IO;
using System.Linq;

namespace Borealis.Shaders;

public sealed partial class SpirvReflection
{
	const int OpSwitch = 251, OpFunction = 54, OpFunctionParameter = 55, OpLoad = 61, OpStore = 62, OpCopyObject = 83, OpImageWrite = 99;
	const int OpSelect = 169, OpPhi = 245, OpLoopMerge = 246, OpSelectionMerge = 247, OpLabel = 248, OpBranch = 249, OpBranchConditional = 250;
	const int OpReturn = 253, OpReturnValue = 254, OpUnreachable = 255, OpConstantTrue = 41, OpConstantFalse = 42, OpIsHelperInvocation = 5381;
	const int OpDecorationGroup = 73, OpGroupDecorate = 74, OpMemberDecorateString = 5633;
	const int ExecutionModelFragment = 4, StoragePhysicalBuffer = 5349, StorageImage = 11;

	static bool IsAtomic( int op ) => op is >= 227 and <= 242 or 318 or 319 or 5614 or 5615 or 6035;

	/// <summary>
	/// A pixel stage that drops the pixels it kills by writing no coverage (its <c>SampleMask</c>) rather than killing
	/// them: each <c>OpKill</c> or <c>OpTerminateInvocation</c> notes the pixel is dropped and leaves the selection it's in,
	/// <c>OpDemoteToHelperInvocation</c> only notes it, and the entry writes the coverage as it returns. What it writes is the
	/// same, and it has no kill or demote, which AMD's drivers draw wrongly in a fast-linked pipeline. Null when it has
	/// nothing to rewrite, or what follows a kill could tell (it writes buffers or images, or asks whether it's a helper),
	/// or a kill's selection doesn't branch directly to a merge without phis on the other path.
	/// </summary>
	public static byte[] CoverageForKills( ReadOnlySpan<byte> spirv )
	{
		var words = Words( spirv );

		uint entry = 0, boolType = 0, uintType = 0, trueId = 0, falseId = 0;
		int entryAt = -1, firstFunction = -1, firstDecoration = -1, firstType = -1, entries = 0;
		var pointers = new Dictionary<uint, (uint Storage, uint Pointee)>();
		var typeOf = new Dictionary<uint, uint>();
		var uintConstants = new Dictionary<uint, uint>();
		var kills = new List<(int At, uint Block)>();
		var demotes = new List<int>();

		// Each block has one two-word OpLabel. An operand with the same bits only affects the capacity hint.
		var labels = words.Count( (2u << 16) | OpLabel );
		var blocks = new Dictionary<uint, (int First, int Terminator, int Merge)>( labels );
		var predecessors = new Dictionary<uint, uint>( labels );
		var returns = new List<(uint Function, int At)>();
		uint function = 0, block = 0;
		int blockFirst = -1, lastMerge = -1;

		for ( int i = 5; i < words.Length; )
		{
			var op = (int)(words[i] & 0xFFFF);
			var count = (int)(words[i] >> 16);
			if ( count == 0 || i + count > words.Length ) throw new InvalidDataException( "Malformed SPIR-V instruction" );

			switch ( op )
			{
				case OpEntryPoint when count > 2:
					if ( words[i + 1] == ExecutionModelFragment )
					{
						entries++;
						entry = words[i + 2];
						entryAt = i;
					}
					break;
				case OpDecorate or OpMemberDecorate or OpDecorationGroup or OpGroupDecorate or OpDecorateId or OpDecorateString or OpMemberDecorateString:
					if ( firstDecoration < 0 ) firstDecoration = i;
					if ( op == OpDecorate && count > 3 && words[i + 2] == DecorationBuiltIn && words[i + 3] == BuiltInSampleMask ) return null;
					break;
				case OpTypeBool:
					boolType = words[i + 1];
					break;
				case OpTypeInt when count > 3 && words[i + 2] == 32 && words[i + 3] == 0:
					uintType = words[i + 1];
					break;
				case OpTypePointer when count > 3:
					pointers[words[i + 1]] = (words[i + 2], words[i + 3]);
					break;
				case OpConstantTrue when count > 2:
					if ( words[i + 1] == boolType ) trueId = words[i + 2];
					break;
				case OpConstantFalse when count > 2:
					if ( words[i + 1] == boolType ) falseId = words[i + 2];
					break;
				case OpConstant when count == 4 && words[i + 1] == uintType && uintType != 0:
					uintConstants.TryAdd( words[i + 3], words[i + 2] );
					break;
				case OpFunction when count > 2:
					if ( firstFunction < 0 ) firstFunction = i;
					function = words[i + 2];
					break;
				case OpLabel:
					block = words[i + 1];
					blockFirst = i + count;
					lastMerge = -1;
					break;
				case OpSelectionMerge or OpLoopMerge:
					lastMerge = i;
					break;
				case OpBranch or OpBranchConditional or OpSwitch or OpReturn or OpReturnValue or OpKill or OpTerminateInvocation or OpUnreachable:
					blocks[block] = (blockFirst, i, lastMerge);
					if ( op == OpBranch ) Edge( block, words[i + 1] );
					else if ( op == OpBranchConditional )
					{
						Edge( block, words[i + 2] );
						Edge( block, words[i + 3] );
					}
					else if ( op == OpSwitch )
					{
						// Its default, then (literal, label) pairs, for a 32-bit selector
						Edge( block, words[i + 2] );
						for ( int w = 4; w < count; w += 2 ) Edge( block, words[i + w] );
					}
					else if ( op is OpKill or OpTerminateInvocation ) kills.Add( (i, block) );
					else if ( op is OpReturn or OpReturnValue ) returns.Add( (function, i) );
					break;
				case OpDemoteToHelperInvocation:
					demotes.Add( i );
					break;
				case OpImageWrite or OpIsHelperInvocation:
					return null;
				case OpStore or OpCopyMemory or OpCopyMemorySized when count > 1:
					if ( !typeOf.TryGetValue( words[i + 1], out var pointer ) || !pointers.TryGetValue( pointer, out var target ) ) return null;
					if ( target.Storage is StorageBuffer or StorageUniform or StoragePhysicalBuffer or StorageImage ) return null;
					break;
				case OpVariable or OpAccessChain or OpInBoundsAccessChain or OpPtrAccessChain or OpFunctionParameter or OpCopyObject or OpLoad or OpSelect or OpPhi when count > 2:
					// Only pointer results can be the destination of a store.
					if ( pointers.ContainsKey( words[i + 1] ) ) typeOf[words[i + 2]] = words[i + 1];
					break;
				default:
					if ( IsAtomic( op ) ) return null;
					break;
			}

			if ( firstType < 0 && op is >= OpTypeVoid and <= 39 ) firstType = i;
			i += count;
		}

		void Edge( uint from, uint to )
		{
			// We only follow a unique predecessor. Zero marks a join (never a SPIR-V id).
			if ( !predecessors.TryAdd( to, from ) ) predecessors[to] = 0;
		}

		if ( entries != 1 || firstFunction < 0 || kills.Count + demotes.Count == 0 ) return null;
		foreach ( var r in returns )
		{
			if ( r.Function == entry && (words[r.At] & 0xFFFF) == OpReturnValue ) return null;
		}

		// Each kill leaves the innermost selection it ends a branch of, for that selection's merge
		var exits = new Dictionary<int, uint>();
		foreach ( var (at, killed) in kills )
		{
			var current = killed;
			uint merge = 0;
			for ( int depth = 0; depth < 16 && merge == 0; depth++ )
			{
				if ( !predecessors.TryGetValue( current, out var from ) || from == 0 || !blocks.TryGetValue( from, out var header ) ) return null;
				var terminator = (int)(words[header.Terminator] & 0xFFFF);
				if ( terminator == OpBranchConditional && header.Merge >= 0 && (words[header.Merge] & 0xFFFF) == OpSelectionMerge )
				{
					// The selection's merge is where this one goes on, not a branch of it: the kill is in the construct around it
					var candidate = words[header.Merge + 1];
					if ( candidate != current )
					{
						// Without a direct edge to the merge, the surviving branch can define values
						// used at or after the merge. Redirecting the kill would skip those definitions.
						if ( words[header.Terminator + 2] != candidate && words[header.Terminator + 3] != candidate ) return null;
						merge = candidate;
					}
					current = from;
				}
				else if ( terminator == OpBranch && header.Merge < 0 ) current = from;
				else return null;
			}

			if ( merge == 0 || !blocks.TryGetValue( merge, out var target ) ) return null;
			if ( (words[target.First] & 0xFFFF) == OpPhi || (words[target.Terminator] & 0xFFFF) == OpUnreachable && target.First == target.Terminator ) return null;
			exits[at] = merge;
		}

		// What it adds: the types and constants it lacks, its coverage output and the flag
		var bound = words[3];
		var globals = new List<uint>();
		if ( boolType == 0 ) globals.AddRange( [2u << 16 | OpTypeBool, boolType = bound++] );
		if ( uintType == 0 ) globals.AddRange( [4u << 16 | OpTypeInt, uintType = bound++, 32, 0] );
		if ( trueId == 0 ) globals.AddRange( [3u << 16 | OpConstantTrue, boolType, trueId = bound++] );
		if ( falseId == 0 ) globals.AddRange( [3u << 16 | OpConstantFalse, boolType, falseId = bound++] );
		uint Constant( uint value )
		{
			if ( uintConstants.TryGetValue( value, out var id ) ) return id;
			uintConstants[value] = id = bound++;
			globals.AddRange( [4u << 16 | OpConstant, uintType, id, value] );
			return id;
		}

		var zero = Constant( 0 );
		var all = Constant( 0xFFFFFFFF );
		var one = Constant( 1 );
		var arrayType = bound++;
		var outArray = bound++;
		var outUint = bound++;
		var privateBool = bound++;
		var mask = bound++;
		var dropped = bound++;
		globals.AddRange( [4u << 16 | OpTypeArray, arrayType, uintType, one] );
		globals.AddRange( [4u << 16 | OpTypePointer, outArray, StorageOutput, arrayType] );
		globals.AddRange( [4u << 16 | OpTypePointer, outUint, StorageOutput, uintType] );
		globals.AddRange( [4u << 16 | OpTypePointer, privateBool, StoragePrivate, boolType] );
		globals.AddRange( [4u << 16 | OpVariable, outArray, mask, StorageOutput] );
		globals.AddRange( [5u << 16 | OpVariable, privateBool, dropped, StoragePrivate, falseId] );

		var decorateAt = firstDecoration >= 0 ? firstDecoration : firstType;
		if ( decorateAt < 0 ) return null;
		var entryReturns = new HashSet<int>( returns.Where( r => r.Function == entry ).Select( r => r.At ) );
		var demoted = new HashSet<int>( demotes );

		// SPIR-V before 1.4 lists only inputs and outputs in an entry point's interface; from 1.4 every global it uses
		var listsPrivate = words[1] >= 0x00010400;
		var edits = new ModuleEdits();
		for ( int i = 5; i < words.Length; )
		{
			var count = (int)(words[i] >> 16);
			if ( i == decorateAt ) edits.Replace( i, 0, [4u << 16 | OpDecorate, mask, DecorationBuiltIn, BuiltInSampleMask] );
			if ( i == firstFunction ) edits.Replace( i, 0, globals.ToArray() );

			if ( i == entryAt )
			{
				uint[] extra = listsPrivate ? [mask, dropped] : [mask];
				edits.Replace( i, 1, [(uint)(count + extra.Length) << 16 | OpEntryPoint] );
				edits.Replace( i + count, 0, extra );
			}
			else if ( exits.TryGetValue( i, out var merge ) )
			{
				edits.Replace( i, count, [3u << 16 | OpStore, dropped, trueId, 2u << 16 | OpBranch, merge] );
			}
			else if ( demoted.Contains( i ) )
			{
				edits.Replace( i, count, [3u << 16 | OpStore, dropped, trueId] );
			}
			else if ( entryReturns.Contains( i ) )
			{
				// Its coverage as it returns: none when it dropped the pixel
				var isDropped = bound++;
				var covered = bound++;
				var element = bound++;
				edits.Replace( i, 0, [
					4u << 16 | OpLoad, boolType, isDropped, dropped,
					6u << 16 | OpSelect, uintType, covered, isDropped, zero, all,
					5u << 16 | OpAccessChain, outUint, element, mask, zero,
					3u << 16 | OpStore, element, covered
				] );
			}

			i += count;
		}

		return edits.Apply( words, bound );
	}
}
