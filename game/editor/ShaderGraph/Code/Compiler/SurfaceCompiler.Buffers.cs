using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	/// <summary>
	/// Scratch space for one generation. Only the finished source and material bindings
	/// escape the compiler. Keep one spare for the next job without waiting on other workers.
	/// </summary>
	private sealed class Buffers
	{
		// Scratch collections reference compiler types from the assembly that rented them.
		[Sandbox.SkipHotload] private static Buffers spare;
		private const int MaxEntries = 16 * 1024;
		private const int MaxChars = 512 * 1024; // At most 1 MiB per UTF-16 buffer.

		// Only the outer compiler emits top-level declarations.
		public StringBuilder Imports => field ??= new();
		public StringBuilder Includes => field ??= new();
		public StringBuilder Header => field ??= new();
		public HashSet<string> Declarations => field ??= new();
		public readonly StringBuilder Body = new();
		public readonly StringBuilder Fields = new();
		public readonly Dictionary<OutputSocket, Slot> Values = new();
		public Dictionary<Value, Value> SharedLocals;
		public OrderedDictionary<GraphNode, Wire> Routes;
		public Stack<(Wire Wire, GraphNode Node, NodeDefinition Definition, Function Function)> Pending;

		private StringBuilder expression;
		public StringBuilder BeginExpression() => (expression ??= new()).Clear();

		public static Buffers Rent()
		{
			var buffers = Interlocked.Exchange( ref spare, null );
			if ( buffers == null ) return new();

			// Clearing a multi-chunk builder can allocate a contiguous buffer. Only pay
			// that cost when another graph will use the space.
			buffers.Imports.Clear();
			buffers.Includes.Clear();
			buffers.Header.Clear();
			buffers.Body.Clear();
			buffers.Fields.Clear();
			return buffers;
		}

		public void ClearStage()
		{
			Values.Clear();
			SharedLocals?.Clear();
		}

		// Never retain unusually large buffers or nodes left on the traversal stack
		// by a rejected wire or cancelled preview.
		public void Return()
		{
			if ( Values.Capacity > MaxEntries || SharedLocals?.Capacity > MaxEntries ) return;
			if ( Pending?.Capacity > MaxEntries || Routes?.Capacity > MaxEntries ) return;
			if ( Imports.Capacity > MaxChars || Includes.Capacity > MaxChars ) return;
			if ( Header.Capacity > MaxChars || Declarations.Capacity > MaxEntries ) return;
			if ( Body.Capacity > MaxChars || Fields.Capacity > MaxChars || expression?.Capacity > MaxChars ) return;

			Declarations.Clear();
			Pending?.Clear();
			Routes?.Clear();
			ClearStage();
			Interlocked.Exchange( ref spare, this );
		}

		// Generated names depend only on the emission index. Function bodies and both
		// stages can use the same strings without sharing their socket or value tables.
		private List<string> localNames, inputNames;
		public string LocalName( int index ) => Name( localNames ??= new(), "v", index );
		public string InputName( int index ) => Name( inputNames ??= new(), "Input", index );

		private static string Name( List<string> names, string prefix, int index )
		{
			if ( index >= MaxEntries ) return $"{prefix}{index}";
			while ( names.Count <= index ) names.Add( $"{prefix}{names.Count}" );
			return names[index];
		}
	}
}
