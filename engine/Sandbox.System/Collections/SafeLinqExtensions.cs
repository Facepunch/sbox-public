using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Linq;

// Addon calls to Enumerable.Concat and SelectMany are redirected here. Global namespace so the rewritten call binds without a using.
[EditorBrowsable( EditorBrowsableState.Never )]
public static class SafeLinqExtensions
{
	public static IEnumerable<TSource> SafeConcat<TSource>( this IEnumerable<TSource> first, IEnumerable<TSource> second )
	{
		return Enumerable.Concat( Enumerated( first ), Enumerated( second ) );
	}

	public static IEnumerable<TResult> SafeSelectMany<TSource, TResult>( this IEnumerable<TSource> source, Func<TSource, IEnumerable<TResult>> selector )
	{
		ArgumentNullException.ThrowIfNull( source );
		ArgumentNullException.ThrowIfNull( selector );

		return Enumerable.SelectMany( source, x => Enumerated( selector( x ) ) );
	}

	// OfType().Select() over an object[] reads an element twice in Last(), once for the type check and once for the
	// selector it reinterprets, so another thread swapping the element in between hands the selector any object
	public static IEnumerable<TResult> SafeOfType<TResult>( this System.Collections.IEnumerable source )
	{
		ArgumentNullException.ThrowIfNull( source );
		return OfTypeEach<TResult>( source );
	}

	static IEnumerable<TResult> OfTypeEach<TResult>( System.Collections.IEnumerable source )
	{
		foreach ( var item in source )
		{
			if ( item is TResult result )
				yield return result;
		}
	}

	// LINQ fills these two with ICollection<T>.CopyTo on an array rented from the shared ArrayPool and sized by an earlier Count:
	// a package collection can keep the array, and a framework one shrinking on another thread leaves pooled data in the result.
	// Arrays and ImmutableArray can't shrink, and LINQ copies an exact List<T> from its span.
	internal static IEnumerable<T> Enumerated<T>( IEnumerable<T> source )
	{
		if ( source is not ICollection<T> || source is T[] || source is ImmutableArray<T> || source.GetType() == typeof( List<T> ) )
			return source;

		return Each( source );
	}

	static IEnumerable<T> Each<T>( IEnumerable<T> source )
	{
		foreach ( var item in source )
			yield return item;
	}
}
