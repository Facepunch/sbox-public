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
	public bool IsInteger => input?.IsInteger ?? model.IsIntegerConstant;
	public float DragStep => model.Kind == "SubgraphInput" && !IsInteger && !IsBoolean ? model.ParameterStep : Input?.DragStep ?? model.ParameterStep;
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
		// Keep legacy fractional defaults intact until edited.
		if ( !IsInteger ) return;
		foreach ( ref var value in values )
		{
			value = input?.IntegerDisplay?.Invoke( value ) ?? (IsIndex ? MathF.Round( value ) : MathF.Truncate( value ));
			if ( IsIndex ) value = MathF.Max( 0, value );
		}
	}

	/// <summary>Bind the same native control to an individual value or a selection.</summary>
	internal SerializedProperty CreateProperty( Action<ReadOnlySpan<float>> set )
	{
		SerializedProperty Bind<T>( Func<ReadOnlySpan<float>, T> read, Action<T> write, Attribute[] attributes = null ) =>
			EditorTypeLibrary.CreateProperty( Label, Getter( read ), write, attributes );
		static int Integer( float value ) => int.CreateSaturating( value );
		var max = input?.MaxIndex ?? MathF.BitDecrement( int.MaxValue );
		float Component( int value ) => Math.Clamp( (float)value, IsIndex ? 0 : int.MinValue, max );
		Attribute[] limits = IsIndex ? [new MinMaxAttribute( 0, max )] : null;
		// A legacy fractional grid must stay visible until the user replaces it.
		if ( Width == 2 && IsIndex )
		{
			Span<float> values = stackalloc float[2];
			ReadValues( values );
			if ( !float.IsInteger( values[0] ) || !float.IsInteger( values[1] ) )
				return Bind<Vector2>( a => new( a[0], a[1] ), v => set( [v.x, v.y] ), limits );
		}
		return Width switch
		{
			1 when IsBoolean => Bind<bool>( a => a[0] != 0, v => set( [v ? 1 : 0] ) ),
			1 when IsInteger => Bind<int>( a => Integer( a[0] ), v => set( [Component( v )] ), limits ),
			2 when IsInteger => Bind<Vector2Int>( a => new( Integer( a[0] ), Integer( a[1] ) ), v => set( [Component( v.x ), Component( v.y )] ), limits ),
			3 when IsInteger => Bind<Vector3Int>( a => new( Integer( a[0] ), Integer( a[1] ), Integer( a[2] ) ), v => set( [Component( v.x ), Component( v.y ), Component( v.z )] ), limits ),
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
