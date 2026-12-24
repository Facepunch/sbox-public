using System;
using System.Collections.Generic;

namespace Editor.ShaderGraph;

internal sealed partial class GraphHistory
{
	private interface IValueChange : IChange
	{
		GraphNode Target => null;
		bool Changed { get; }
	}

	// A command can interleave surface and scene edits. Keep a single pair of endpoints
	// for each so returning to the original settings preserves the redo branch.
	private SettingChange<GraphOptions> optionsChange;
	private SettingChange<PreviewState> previewChange;

	private sealed class SettingChange<T>( GraphDocument document, T start, Action<GraphDocument, T> apply )
		: IValueChange where T : struct, IEquatable<T>
	{
		public T End;
		public bool Changed => !start.Equals( End );
		public void Undo() => apply( document, start );
		public void Redo() => apply( document, End );
	}

	internal void SetOptions( GraphDocument document, GraphOptions value ) =>
		SetDocumentValue( ref optionsChange, document, document.Options, value, static ( d, v ) => d.ApplyOptions( v ) );

	internal void SetPreview( GraphDocument document, PreviewState value ) =>
		SetDocumentValue( ref previewChange, document, document.Preview, value, static ( d, v ) => d.ApplyPreview( v ) );

	private void SetDocumentValue<T>( ref SettingChange<T> change, GraphDocument document, T current, T value, Action<GraphDocument, T> apply )
		where T : struct, IEquatable<T>
	{
		if ( current.Equals( value ) ) return;
		if ( pending == null )
		{
			apply( document, value );
			return;
		}
		bool repeated = change != null;
		change ??= new( document, current, apply );
		change.End = value;
		RecordValue( change, repeated: repeated );
	}

	/// <summary>Undo restores typed values without reading or rewriting the asset.</summary>
	private abstract class ValueChange( GraphDocument document, GraphNode node ) : IValueChange
	{
		public GraphNode Target => node;
		protected readonly GraphNode.SavedValue Start = node.CaptureValue();
		public bool Changed { get; protected set; }

		public void Undo() => Set( restore: true );
		public void Redo() => Set( restore: !Changed );
		protected abstract void Apply( GraphNode target );

		private void Set( bool restore )
		{
			if ( restore ) node.RestoreValue( Start );
			else Apply( node );
			document.NotifyShaderNodeChanged( node, new PreviewEdit() );
		}
	}

	private sealed class ConstantChange( GraphDocument document, GraphNode node, int width )
		: ValueChange( document, node )
	{
		private readonly float[] end = new float[width];

		public void Update( ReadOnlySpan<float> value )
		{
			Changed = !GraphNumbers.SameBits( value, Start.Components );
			value.CopyTo( end );
		}

		protected override void Apply( GraphNode target ) => target.SetConstant( end );
	}

	private sealed class InputChange( GraphDocument document, GraphNode node, ShaderInput input ) : IValueChange
	{
		public readonly bool HadOverride = node.HasOverride( input );
		private readonly float[] start = node.CaptureComponents( input );
		private readonly GraphNode.SavedInput original = node.CaptureInput( input );
		private float[] end;
		private bool reset;
		public bool Changed => reset ? HadOverride : !HadOverride || !AtStart( end );
		public bool AtStart( ReadOnlySpan<float> values ) => !values.IsEmpty && GraphNumbers.SameBits( start, values );

		public GraphNode Target => node;
		public string Port => input.Name;

		public bool Update( ReadOnlySpan<float> value )
		{
			if ( value.IsEmpty ? reset : !reset && GraphNumbers.SameBits( end, value ) ) return false;
			reset = value.IsEmpty;
			if ( !reset ) value.CopyTo( end ??= new float[input.Width] );
			return true;
		}

		public void Undo() => Apply( original );
		public void Redo() => Apply( Changed ? new( false, reset ? null : end ) : original );

		private void Apply( GraphNode.SavedInput value )
		{
			node.SetOverride( input, value );
			document.NotifyInputChanged( node, input );
		}
	}

	internal void SetInput( GraphDocument document, GraphNode node, ShaderInput input, ReadOnlySpan<float> value )
	{
		var change = Previous<InputChange>( node );
		bool first = change?.Port != input.Name;
		if ( first ) change = new( document, node, input );

		// Dragging back to the original value restores each target's own override state.
		// A first explicit write to a function argument can still pin its current default.
		if ( !first && EditingValue && change.AtStart( value ) )
		{
			if ( !pending.SharedValue && pending.Changes.Count == 1 ) { Cancel(); return; }
			if ( !change.HadOverride ) value = default;
		}
		else if ( !value.IsEmpty && !input.IsFunctionArgument && input.MatchesDefault( value ) ) value = default;
		if ( !change.Update( value ) || (first && !change.Changed) ) return;
		RecordValue( change, input.Name, repeated: !first );
	}

	private sealed class NodeSettingChange<T>( GraphDocument document, GraphNode node, GraphNode.ISetting<T> setting ) : IValueChange
	{
		private readonly T start = setting.Value;
		public T End;
		public GraphNode Target => node;
		public bool Changed => !EqualityComparer<T>.Default.Equals( start, End );
		public void Undo() => setting.Apply( document, node, start );
		public void Redo() => setting.Apply( document, node, End );
	}

	// Each setting owns one pair of endpoints even when a command interleaves fields.
	private Dictionary<object, IValueChange> settingChanges;

	internal void SetSetting<T>( GraphDocument document, GraphNode node, GraphNode.ISetting<T> setting, T value, string previewPort = null )
	{
		if ( pending == null )
		{
			setting.Apply( document, node, value );
			return;
		}

		settingChanges ??= new( ReferenceEqualityComparer.Instance );
		bool repeated = settingChanges.TryGetValue( setting, out var existing );
		var change = (NodeSettingChange<T>)existing ?? new( document, node, setting );
		if ( !repeated ) settingChanges.Add( setting, change );
		change.End = value;
		pending.OnlyPreviewBindings &= previewPort != null;
		RecordValue( change, previewPort, repeated );
	}

	// A function has one result node. Keep the declarations themselves so replay can
	// restore every affected port together, including the original preview routing.
	private sealed class OutputChange( GraphDocument document, GraphNode node, GraphDocument.OutputEdit edit ) : IValueChange
	{
		private readonly FunctionReturns start = node.Returns;
		public GraphNode Target => node;
		public FunctionReturns End;
		public bool Changed => !start.Matches( End );
		public void Undo() => document.ApplyOutputs( node, start, edit );
		public void Redo() => document.ApplyOutputs( node, End, edit );
		public GraphDocument.OutputEdit Kind => edit;
	}

	internal void SetOutputs( GraphDocument document, GraphNode node, FunctionReturns ports,
		GraphDocument.OutputEdit edit = GraphDocument.OutputEdit.Layout )
	{
		if ( ReferenceEquals( node.Returns, ports ) ) return;
		if ( pending == null )
		{
			document.ApplyOutputs( node, ports, edit );
			return;
		}
		var change = Previous<OutputChange>( node );
		if ( change?.Kind != edit ) change = new( document, node, edit );
		change.End = ports;
		pending.OnlyPreviewBindings = false;
		RecordValue( change );
	}

	// A single-node drag updates the most recent change. A shared drag interleaves targets.
	private T Previous<T>( GraphNode node ) where T : class, IValueChange
	{
		if ( pending?.Changes is not { Count: > 0 } changes ) return null;
		int index = changes.Count - 1;
		if ( pending.SharedValue && !pending.Edit.PreviewBindings.TryGetValue( (node, pending.Edit.Port), out index ) ) return null;
		return changes[index] is T last && last.Target == node ? last : null;
	}

	private void RecordValue( IValueChange change, string port = null, bool repeated = false )
	{
		if ( pending != null )
		{
			if ( !repeated && (pending.Changes.Count == 0 || pending.Changes[^1] != change) )
			{
				pending.Changes.Add( change );
				if ( change.Target is not {} node ) pending.OnlyPreviewBindings = false;
				else if ( pending.OnlyPreviewBindings && !pending.HasStructuralChanges && pending.Edit.ValueNode == null )
					(pending.Edit.PreviewBindings ??= new()).TryAdd( (node, port), pending.Changes.Count - 1 );
			}
			else pending.RevisitedField = true;
			pending.Version = ++nextVersion;
		}
		change.Redo();
	}

	internal void SetConstant( GraphDocument document, GraphNode node, ReadOnlySpan<float> value )
	{
		if ( node.MatchesConstant( value ) ) return;
		var change = Previous<ConstantChange>( node );
		bool repeated = change != null;
		change ??= new( document, node, value.Length );
		change.Update( value );
		RecordValue( change, repeated: repeated );
	}
}
