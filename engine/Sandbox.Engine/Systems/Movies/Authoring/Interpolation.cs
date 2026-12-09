using System.Numerics;
using System.Runtime.CompilerServices;
using Sandbox.Utility;

namespace Sandbox.MovieMaker;

#nullable enable

[Expose]
public enum InterpolationMode
{
	[Title( "None" )]
	None,

	[Title( "Linear" )]
	Linear,

	[Title( "Ease In" )]
	QuadraticIn,

	[Title( "Ease Out" )]
	QuadraticOut,

	[Title( "Ease In Out" )]
	QuadraticInOut
}

[Expose]
public static class InterpolationExtensions
{
	public static float Apply( this InterpolationMode interpolation, float t ) => interpolation switch
	{
		InterpolationMode.Linear => t,
		InterpolationMode.QuadraticIn => Easing.QuadraticIn( t ),
		InterpolationMode.QuadraticOut => Easing.QuadraticOut( t ),
		InterpolationMode.QuadraticInOut => Easing.QuadraticInOut( t ),
		_ => 0f
	};
}

[Expose]
public interface ITransformer<T>
{
	T Identity => default!;

	T Invert( T value );
	T Apply( T outer, T inner );

	public T Difference( T from, T to ) => Apply( Invert( from ), to );
}

[Expose]
public static class Transformer
{
	[SkipHotload]
	private static ConditionalWeakTable<Type, ITransformer<object?>?> Cache { get; } = new();

	public static ITransformer<object?>? GetDefault( Type type )
	{
		if ( Cache.TryGetValue( type, out var transformer ) ) return transformer;

		try
		{
			var transformerType = typeof( LocalTransformerWrapper<> )
				.MakeGenericType( type );

			transformer = (ITransformer<object?>?)Activator.CreateInstance( transformerType );

			Cache.AddOrUpdate( type, transformer );
			return transformer;
		}
		catch
		{
			Cache.AddOrUpdate( type, null );
			return null;
		}
	}

	public static bool CanTransform( Type type ) => GetDefault( type ) is not null;

	public static ITransformer<T>? GetDefault<T>()
	{
		// TODO: type library lookup?

		return DefaultTransformer.Instance as ITransformer<T>;
	}

	public static ITransformer<T> GetDefaultOrThrow<T>() =>
		GetDefault<T>() ?? throw new Exception( $"Type {typeof( T )} can't be transformed to local." );
}

file interface INumericTransformer<T> : ITransformer<T>
	where T : INumber<T>
{
	T ITransformer<T>.Invert( T value ) => -value;
	T ITransformer<T>.Apply( T outer, T inner ) => outer + inner;
}

file sealed class DefaultTransformer :
	INumericTransformer<int>, INumericTransformer<float>, INumericTransformer<double>,
	ITransformer<Vector2>, ITransformer<Vector3>, ITransformer<Vector4>,
	ITransformer<Rotation>, ITransformer<Angles>,
	ITransformer<Color>,
	ITransformer<Transform>
{
	public static DefaultTransformer Instance { get; } = new();

	Rotation ITransformer<Rotation>.Identity => Rotation.Identity;

	public Color Invert( Color value ) => new( -value.r, -value.g, -value.b, -value.a );
	public Color Apply( Color outer, Color inner ) => outer + inner;

	public Angles Invert( Angles value ) => value.ToRotation().Inverse;
	public Angles Apply( Angles outer, Angles inner ) => outer.ToRotation() * inner.ToRotation();

	public Rotation Invert( Rotation value ) => value.Inverse;
	public Rotation Apply( Rotation outer, Rotation inner ) => outer * inner;

	public Vector4 Invert( Vector4 value ) => -value;
	public Vector4 Apply( Vector4 outer, Vector4 inner ) => outer + inner;

	public Vector3 Invert( Vector3 value ) => -value;
	public Vector3 Apply( Vector3 outer, Vector3 inner ) => outer + inner;

	public Vector2 Invert( Vector2 value ) => -value;
	public Vector2 Apply( Vector2 outer, Vector2 inner ) => outer + inner;

	public Transform Invert( Transform value ) => value.ToLocal( Transform.Zero );
	public Transform Apply( Transform outer, Transform inner ) => outer.ToWorld( inner );
}

file sealed class LocalTransformerWrapper<T> : ITransformer<object?>
{
	private readonly ITransformer<T> _inner;

	public LocalTransformerWrapper()
	{
		_inner = Transformer.GetDefaultOrThrow<T>();
	}

	public object? Invert( object? value )
	{
		return _inner.Invert( (T)value! );
	}

	public object? Apply( object? outer, object? inner )
	{
		return _inner.Apply( (T)outer!, (T)inner! );
	}
}
