using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

internal readonly record struct FunctionOutput( string Name, string Type, string Label, string Channel, int Priority, int Index, string NewId = null )
{
	public int Width => FunctionGraph.PortWidth( Type );
	public NumberKind Kind => FunctionGraph.Kind( Type );
	public string DisplayName => Label ?? Name;
}

/// <summary>Immutable return declarations shared by the editor and preview workers until the interface changes.</summary>
internal sealed record FunctionReturns
{
	private readonly string nodeId;
	// One-based position of the first unreadable entry. Zero means the list itself is missing.
	private readonly int? invalidEntry;
	private readonly Dictionary<string, int> byName;
	private readonly HashSet<string> duplicates;
	public ICollection<string> Names { get; }
	public int NamedCount { get; }
	public bool HasUnnamed => NamedCount != Count;
	public bool HasMultiple => byName.Count > 1;
	public FunctionOutput[] Declared { get; private init; }
	private readonly int[] priorityOrder;
	public int Count => Declared.Length;

	// Sockets use priority order. The asset keeps declaration order and extension data.
	public ref readonly FunctionOutput this[int index] => ref Declared[priorityOrder?[index] ?? index];

	internal FunctionReturns( string nodeId, FunctionOutput[] ports, int? invalidEntry )
	{
		this.nodeId = nodeId;
		this.invalidEntry = invalidEntry;
		Declared = ports;
		byName = new( ports.Length );
		bool sorted = true;
		for ( int i = 0; i < ports.Length; i++ )
		{
			if ( i > 0 && ports[i].Priority < ports[i - 1].Priority ) sorted = false;
			if ( ports[i].Name is not {} name ) continue;
			NamedCount++;
			if ( !byName.TryAdd( name, i ) ) (duplicates ??= new()).Add( name );
		}
		if ( !HasUnnamed && !HasInvalidEntries ) Names = byName.Keys;
		// Ties keep their authored order, including the last preview mapping for a channel.
		if ( !sorted ) priorityOrder = Enumerable.Range( 0, ports.Length ).OrderBy( i => ports[i].Priority ).ToArray();
	}

	// Edits to existing ports share the lookup table. No snapshot held by a worker or
	// undo step is mutated, even when a channel has several previous owners.
	internal FunctionReturns Replace( FunctionOutput port )
	{
		var ports = (FunctionOutput[])Declared.Clone();
		ports[byName[port.Name]] = port;
		return this with { Declared = ports };
	}

	internal bool CanReorder => HasMultiple && !HasUnnamed && !HasInvalidEntries && duplicates == null;

	internal FunctionReturns Move( string from, string to )
	{
		if ( !CanReorder || from == to || !byName.ContainsKey( from ) || !byName.ContainsKey( to ) ) return this;

		var order = Enumerable.Range( 0, Count ).Select( i => this[i].Name ).ToList();
		var target = order.IndexOf( to );
		order.Remove( from );
		order.Insert( target, from );

		var ports = (FunctionOutput[])Declared.Clone();
		for ( int i = 0; i < order.Count; i++ )
		{
			var index = byName[order[i]];
			ports[index] = ports[index] with { Priority = i };
		}
		return new( nodeId, ports, invalidEntry );
	}

	internal FunctionReturns MapChannel( string key, string channel )
	{
		FunctionOutput[] changed = null;
		for ( int i = 0; i < Declared.Length; ++i )
		{
			var port = Declared[i];
			if ( port.Name != key && (channel == null || port.Channel != channel) ) continue;
			var next = port.Name == key ? channel : null;
			if ( port.Channel == next ) continue;
			changed ??= (FunctionOutput[])Declared.Clone();
			changed[i] = port with { Channel = next };
		}
		return changed == null ? this : this with { Declared = changed };
	}

	internal bool HasInvalidEntries => invalidEntry.HasValue;
	private GraphDiagnostic ListError => invalidEntry switch
	{
		null => null,
		0 => new( "Error", "Restore the function output list on the Function Result node.", nodeId, "FunctionOutputs" ),
		_ => new( "Error", $"Repair or remove function output entry {invalidEntry}. Each output needs a name and type.", nodeId, "FunctionOutputs" )
	};

	internal bool Matches( FunctionReturns other ) =>
		ReferenceEquals( this, other ) || (invalidEntry == other.invalidEntry && Declared.AsSpan().SequenceEqual( other.Declared ));

	internal FunctionReturns Add( FunctionOutput port ) => new( nodeId, [.. Declared, port], invalidEntry );

	internal FunctionReturns Remove( string key )
	{
		var entry = invalidEntry;
		if ( invalidEntry is > 0 )
			foreach ( var port in Declared.AsSpan( 0, invalidEntry.Value - 1 ) )
				if ( port.Name == key ) entry--;
		return new( nodeId, Array.FindAll( Declared, p => p.Name != key ), entry );
	}

	// The inspector can still show the first readable declaration of an ambiguous imported key.
	internal FunctionOutput? First( string name ) =>
		name != null && byName.TryGetValue( name, out var index ) ? Declared[index] : null;

	internal void Validate( bool allowEmpty )
	{
		if ( ListError is {} error ) throw new GraphCompileException( error );
		if ( !allowEmpty && Declared.Length == 0 )
			throw GraphCompileException.At( nodeId, "FunctionOutputs", "This function has no outputs. Select a node that produces a value and choose Expose function output in Properties." );
		if ( byName.Count == Declared.Length ) return;
		var seen = new HashSet<string>();
		for ( int i = 0; i < Count; i++ )
		{
			if ( this[i].Name is not {} name )
				throw GraphCompileException.At( nodeId, "Name", $"Function output {i + 1} needs a socket name." );
			if ( !seen.Add( name ) )
				throw GraphCompileException.At( nodeId, name, $"Duplicate function output '{name}'." );
		}
	}

	internal ICollection<string> RequireNames( string asset )
	{
		if ( Names != null ) return Names;
		var diagnostic = ListError ?? new GraphDiagnostic( "Error", "Give every function output a name.", nodeId, "FunctionOutputs" );
		throw new GraphCompileException( diagnostic with { Asset = asset } );
	}

	internal FunctionOutput? Find( string name )
	{
		if ( ListError is {} error ) throw new GraphCompileException( error );
		// Duplicate names are ambiguous only when a caller requests that particular return.
		if ( duplicates?.Contains( name ) == true ) throw GraphCompileException.At( nodeId, name, $"Duplicate function output '{name}'." );
		return First( name );
	}
}
