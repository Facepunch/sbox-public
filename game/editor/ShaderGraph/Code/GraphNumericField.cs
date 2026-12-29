using Sandbox;
using System;

namespace Editor.ShaderGraph;

/// <summary>A numeric constant or unplugged input as seen by the editor controls.</summary>
internal sealed class GraphNumericField( GraphDocument document, GraphNode model, int width, ShaderInput input )
{
	public GraphNode Node => model;
	public bool Missing => input is { IsRequired: true } && !model.HasOverride( input );
	public int Width => width;
	public bool IsIndex => input is { IsIndex: true };
	public float DragStep => Input?.DragStep ?? model.ParameterStep;
	public string Label => input?.Label ?? "Value";
	public readonly bool IsBoolean = width == 1 && input != null && document.Describe( model )?.IsBoolean( input.Name, false ) == true;
	public bool IsSlider => input == null && model.ControlType == NumericControl.Slider;
	public bool IsColor => input == null ? Width >= 3 && model.ControlType == NumericControl.Color
		: Width == 3 && input.IsRgb;

	// A shared edit can touch a function call before its control next polls the value.
	// Resolve each inherited input once per change, whether it is read or written first.
	private long defaults = document.FunctionDefaultsRevision;
	public ShaderInput Input
	{
		get
		{
			if ( input is { IsFunctionArgument: true } && defaults != document.FunctionDefaultsRevision )
			{
				input = document.EditableInput( model, input.Name );
				defaults = document.FunctionDefaultsRevision;
			}
			return input;
		}
	}

	public void ReadValues( Span<float> values )
	{
		if ( input == null ) model.Constant( Width ).CopyTo( values );
		else model.ReadValues( Input, values );
		// Compare masks by truth value for multi-selection, keeping the original number until edited.
		if ( IsBoolean && values[0] != 0 ) values[0] = 1;
		// Show the nearest layer for older fractional defaults without rewriting the graph.
		if ( IsIndex ) values[0] = MathF.Max( 0, MathF.Round( values[0] ) );
	}

	/// <summary>Bind the same native control to an individual value or a selection.</summary>
	internal SerializedProperty CreateProperty( Action<ReadOnlySpan<float>> set )
	{
		SerializedProperty Bind<T>( Func<ReadOnlySpan<float>, T> read, Action<T> write, Attribute[] attributes = null ) =>
			EditorTypeLibrary.CreateProperty( Label, Getter( read ), write, attributes );
		return Width switch
		{
			1 when IsBoolean => Bind<bool>( a => a[0] != 0, v => set( [v ? 1 : 0] ) ),
			1 when IsIndex => Bind<int>( a => int.CreateSaturating( a[0] ), v => set( [Math.Max( 0, v )] ), [new MinMaxAttribute( 0, int.MaxValue )] ),
			1 => Bind<float>( a => a[0], v => set( [v] ) ),
			2 => Bind<Vector2>( a => new( a[0], a[1] ), v => set( [v.x, v.y] ) ),
			3 when IsColor => Bind<Color>( a => new( a[0], a[1], a[2] ), v => set( [v.r, v.g, v.b] ), [new ColorUsageAttribute( hasAlpha: false )] ),
			3 => Bind<Vector3>( a => new( a[0], a[1], a[2] ), v => set( [v.x, v.y, v.z] ) ),
			4 when IsColor => Bind<Color>( a => new( a[0], a[1], a[2], a[3] ), v => set( [v.r, v.g, v.b, v.a] ) ),
			4 => Bind<Vector4>( a => new( a[0], a[1], a[2], a[3] ), v => set( [v.x, v.y, v.z, v.w] ) ),
			_ => throw new ArgumentOutOfRangeException( nameof( Width ) )
		};
	}

	/// <summary>Native controls can poll freely. Edits and history replay advance the node revision.</summary>
	private Func<T> Getter<T>( Func<ReadOnlySpan<float>, T> convert )
	{
		if ( input == null )
		{
			// Validate an imported constant before creating the control so the inspector can offer repair.
			model.Constant( Width );
			return () => convert( model.Constant( Width ) );
		}
		T Read()
		{
			Span<float> values = stackalloc float[Width];
			ReadValues( values );
			return convert( values );
		}

		// Only calling nodes inherit values from another document. Preserve the control while its default changes.
		var revision = model.SnapshotRevision;
		var source = Input;
		var typed = Read();
		return () =>
		{
			if ( revision != model.SnapshotRevision || !ReferenceEquals( source, Input ) )
			{
				source = Input;
				typed = Read();
				revision = model.SnapshotRevision;
			}
			return typed;
		};
	}

	// Repeated control samples can skip history and preview updates. An input may still need an explicit override.
	public bool IsUnchangedConstant( ReadOnlySpan<float> values ) => input == null && model.MatchesConstant( values );

	public void Set( ReadOnlySpan<float> values )
	{
		if ( input == null ) document.SetConstantComponents( model, Width, values );
		else document.SetInput( model, Input, values );
	}
}
