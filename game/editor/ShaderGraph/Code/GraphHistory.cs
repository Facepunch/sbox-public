using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

/// <summary>Each document owns its history. Gestures retain only changed fields and inserted or removed nodes.</summary>
internal sealed partial class GraphHistory
{
	private interface IChange
	{
		void Undo();
		void Redo();
	}
	private sealed class StructuralChange( Action undo, Action redo, GraphNode node ) : IChange
	{
		public GraphNode Node => node;
		public void Undo() => undo();
		public void Redo() => redo();
	}
	internal sealed record Edit( string Name, string Level, string ValueNode, string Port, bool LayoutOnly )
	{
		// Repairing an enclosing settings block can affect more than the selected control.
		public string Port { get; set; } = Port;
		public (string[] Before, string[] After)? Selection { get; set; }
		/// <summary>Roots replaced on one canvas level. Surviving nodes keep their native widgets.</summary>
		public (string Level, string[] Before, string[] After)? VisibleNodes { get; set; }
		/// <summary>Inputs of explicitly selected wires, independent of wires lost with a deleted node.</summary>
		public HashSet<(string Node, string Port)> DeletedWires { get; set; }
		public bool AffectsShader { get; set; }
		// Grouping can replace an entire canvas selection while leaving every shader wire intact.
		public bool CanReuseShader => !AffectsShader && (LayoutOnly || VisibleNodes.HasValue || Port == "Step");
		public bool InstancesChanged { get; set; }
		public bool IsParameterRename { get; set; }
		public bool RepairsValue { get; set; }
		// A shared drag looks up its existing changes here. Replay only needs the keys.
		public Dictionary<(GraphNode Node, string Port), int> PreviewBindings { get; set; }
		/// <summary>Roots added to this edit's canvas level. Empty when the insertion happened in another group.</summary>
		public string[] InsertedRoots { get; set; }
		public (string Node, string Port, string Before, string After)? Wire { get; set; }
	}
	private sealed class Step( Edit edit )
	{
		public Edit Edit { get; } = edit;
		public long Version;
		public long ShaderVersion;
		public List<IChange> Changes { get; } = new();
		public Dictionary<(GraphNode Node, string Port), WireChange> Wires;
		public Dictionary<GraphNode, CommentChange> Comments;
		public bool InstancesUpdated;
		public bool HasStructuralChanges;
		public bool OnlyPreviewBindings = true;
		public bool RevisitedField;
		public bool SharedValue;

		public bool HasNetChanges()
		{
			if ( Changes.Count == 0 ) return false;
			if ( HasStructuralChanges || !RevisitedField ) return true;
			// Compare only the fields touched by a gesture that doubled back.
			foreach ( var change in Changes )
				if ( change is IValueChange { Changed: true } ) return true;
			return false;
		}
	}

	private readonly List<Step> steps = new();
	private Step pending;
	private long savedVersion;
	private int cursor;
	private long nextVersion;
	// Undo and rollback restore the earlier step's token. A new branch always gets a fresh one.
	public long Version => pending?.Changes.Count > 0 ? pending.Version : Current?.Version ?? 0;
	private Step Current => cursor == 0 ? null : steps[cursor - 1];
	/// <summary>Layout edits inherit the shader version, including when history forks after an undo.</summary>
	public long ShaderVersion => pending?.Changes.Count > 0 && !pending.Edit.CanReuseShader
		? pending.Version : Current?.ShaderVersion ?? 0;

	/// <summary>The actions replay would take, including an unfinished gesture.</summary>
	public (string Undo, string Redo) ActionNames => HasPendingChanges
		? (pending.Edit.Name, null)
		: (Current?.Edit.Name, cursor < steps.Count ? steps[cursor].Edit.Name : null);

	public bool Recording => pending != null;
	public bool HasPendingChanges => pending?.HasNetChanges() == true;
	public Edit PendingEdit => pending?.Edit;
	public long ShaderRevision { get; private set; }

	// Constants, ramps and texture defaults edit the whole node. Each socket or option has its own preview field.
	internal readonly record struct PreviewEdit( ShaderInput Input = null, GraphNode.OptionEdit Option = null )
	{
		public string Port => Input?.Name ?? Option?.Name;
	}

	// An open function collects changed values until its next frame. One structural
	// change invalidates the whole batch, even when it is followed by more drags.
	private Dictionary<(GraphNode Node, string Port), PreviewEdit> functionChanges;
	internal Dictionary<(GraphNode Node, string Port), PreviewEdit> PreviewChanges { get; private set; }

	internal void BeginFunctionFrame()
	{
		functionChanges ??= new();
		functionChanges.Clear();
		PreviewChanges = functionChanges;
	}

	public void MarkShaderChanged( GraphNode node = null, PreviewEdit? value = null )
	{
		if ( value is {} edit ) PreviewChanges?.TryAdd( (node, edit.Port), edit );
		else PreviewChanges = null;
		ShaderRevision++;
		if ( pending != null ) pending.Edit.AffectsShader = true;
	}

	public void NoteInsertion( string level, IEnumerable<string> roots )
	{
		if ( pending != null ) pending.Edit.InsertedRoots = pending.Edit.Level == level ? roots.ToArray() : [];
	}
	public bool EditingValue => pending?.Edit.ValueNode != null || pending?.SharedValue == true;
	public bool Dirty => Version != savedVersion;

	public Edit Begin( string name, string level, string valueNode = null, string port = null, bool layoutOnly = false )
	{
		Commit();
		pending = new( new( name, level, valueNode, port, layoutOnly ) );
		return pending.Edit;
	}

	public void Record( Action undo, Action redo, GraphNode node = null )
	{
		if ( pending == null ) return;
		pending.HasStructuralChanges = true;
		pending.Version = ++nextVersion;
		pending.Changes.Add( new StructuralChange( undo, redo, node ) );
	}

	public void BeginValue( string name, string level, string node, string port = null, int count = 1 )
	{
		if ( EditingValue && pending.Edit.ValueNode == node && pending.Edit.Port == port ) return;
		var edit = Begin( name, level, node, port );
		if ( node != null ) return;

		// A shared inspector row edits one port on each target.
		pending.SharedValue = true;
		pending.Changes.EnsureCapacity( count );
		edit.PreviewBindings = new( count );
	}

	// Keep one pair of endpoints per destination. A drag may detach and reconnect several times.
	private sealed class WireChange( GraphDocument document, GraphNode node, string port, OutputSocket? start ) : IValueChange
	{
		public GraphNode Target => node;
		public OutputSocket? End;
		public bool Changed => start != End;
		public bool Disconnected => start.HasValue && !End.HasValue;
		public (string Node, string Port, string Before, string After) Wire => (node.Id, port, start?.Node, End?.Node);
		public void Undo() => Apply( start );
		public void Redo() => Apply( End );

		private void Apply( OutputSocket? source )
		{
			node.SetSource( port, source );
			document.NotifyShaderNodeChanged( node );
		}
	}

	// A selection can include both nodes and their wires.
	internal void NoteSelectedWires()
	{
		if ( pending?.Wires is not {} wires ) return;
		pending.Edit.VisibleNodes = (pending.Edit.Level, [], []);
		pending.Edit.DeletedWires = wires.Keys.Select( key => (key.Node.Id, key.Port) ).ToHashSet();
	}

	internal bool AnyDisconnection( Func<GraphNode, string, bool> matches )
	{
		if ( pending?.Wires == null ) return false;
		foreach ( var ((node, port), wire) in pending.Wires )
			if ( wire.Disconnected && matches( node, port ) ) return true;
		return false;
	}

	internal bool WasDisconnected( GraphNode node, string port ) =>
		pending?.Wires?.GetValueOrDefault( (node, port) )?.Disconnected == true;

	internal (string Node, string Port, string Before, string After)? SingleWire =>
		pending?.Changes is [WireChange wire] ? wire.Wire : null;

	internal void SetWire( GraphDocument document, GraphNode node, string port, OutputSocket? source )
	{
		var current = node.Source( port );
		if ( current == source ) return;
		if ( pending != null )
		{
			pending.Wires ??= new();
			if ( !pending.Wires.TryGetValue( (node, port), out var change ) )
			{
				change = new( document, node, port, current );
				pending.Wires.Add( (node, port), change );
				pending.Changes.Add( change );
			}
			else pending.RevisitedField = true;
			change.End = source;
			pending.Edit.InsertedRoots = null;
			pending.OnlyPreviewBindings = false;
			pending.Version = ++nextVersion;
		}
		node.SetSource( port, source );
		document.NotifyShaderNodeChanged( node );
	}

	internal Action<HashSet<GraphNode>> UpdateInstances;

	// MCP validates before it saves. An ordinary editor transaction reaches this point on commit.
	internal void FlushInstances()
	{
		if ( pending == null || pending.InstancesUpdated || UpdateInstances == null || !HasPendingChanges ) return;
		pending.InstancesUpdated = true;
		var changed = pending.Changes.Select( change => change switch
		{
			StructuralChange structure => structure.Node,
			MoveChange move => move.Node,
			IValueChange value => value.Target,
			_ => null
		} ).Where( node => node != null ).ToHashSet();
		try { UpdateInstances( changed ); }
		catch { Cancel(); throw; }
	}

	public Edit Commit( (string[] Before, string[] After)? selection = null )
	{
		FlushInstances();
		Edit committed = null;
		if ( HasPendingChanges )
		{
			// Only a single socket change can replay against the existing canvas items.
			pending.Edit.Wire = SingleWire;
			if ( !pending.OnlyPreviewBindings || pending.HasStructuralChanges || selection != null ) pending.Edit.PreviewBindings = null;
			pending.Edit.Selection = selection;
			pending.ShaderVersion = ShaderVersion;
			// Only the active gesture needs lookup tables. Undo and redo use the ordered changes.
			pending.Wires = null;
			steps.RemoveRange( cursor, steps.Count - cursor );
			steps.Add( pending );
			cursor++;
			committed = pending.Edit;
		}
		EndStep();
		return committed;
	}

	/// <summary>Keep the displaced redo branch until an automatic save succeeds.
	/// A failed write can only retract this edit while it is still the last action.</summary>
	internal Func<bool> CommitForSave()
	{
		var step = pending;
		var redo = cursor == steps.Count ? null : steps.GetRange( cursor, steps.Count - cursor );
		Commit();
		return () =>
		{
			if ( Recording || Current != step || cursor != steps.Count ) return false;
			Replay( false );
			steps.RemoveAt( cursor );
			if ( redo != null ) steps.AddRange( redo );
			return true;
		};
	}

	private void EndStep()
	{
		settingChanges?.Clear();
		moves?.Clear();
		optionsChange = null;
		previewChange = null;
		pending = null;
	}

	public void MarkSaved() { Commit(); MarkSaved( Version ); }
	public void MarkSaved( long version ) => savedVersion = version;

	/// <summary>Roll back a rejected command without disturbing the saved state or the redo branch.</summary>
	public void Cancel()
	{
		if ( pending == null ) return;
		var changes = pending.Changes;
		EndStep();
		for ( int i = changes.Count - 1; i >= 0; i-- ) changes[i].Undo();
	}

	public Edit Replay( bool forward, Action<string> restorePosition = null )
	{
		Commit();
		if ( forward ? cursor == steps.Count : cursor == 0 ) return null;
		var step = forward ? steps[cursor++] : steps[--cursor];
		if ( forward ) foreach ( var change in step.Changes ) change.Redo();
		else for ( int i = step.Changes.Count - 1; i >= 0; i-- ) step.Changes[i].Undo();
		if ( step.Edit.LayoutOnly && restorePosition != null )
		{
			foreach ( var change in step.Changes )
				if ( change is MoveChange move && step.Comments?.ContainsKey( move.Node ) != true )
					restorePosition( move.Node.Id );
				else if ( change is IValueChange { Target: {} node } ) restorePosition( node.Id );
			if ( step.Comments != null )
				foreach ( var node in step.Comments.Keys ) restorePosition( node.Id );
		}
		return step.Edit;
	}
}
