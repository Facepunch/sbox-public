using Sandbox.MovieMaker;

namespace Sandbox.MovieMaker;

#nullable enable

[Expose]
public abstract record InterpolateOperation<T>( PropertySignal<T> First, PropertySignal<T> Second ) : BinaryOperation<T>( First, Second )
{
	[SkipHotload]
	private static readonly IInterpolator<T> _interpolator = Interpolator.GetDefaultOrThrow<T>();

	public abstract float GetAlpha( MovieTime time );

	public override T GetValue( MovieTime time ) =>
		_interpolator.Interpolate( First.GetValue( time ), Second.GetValue( time ), GetAlpha( time ) );
}
