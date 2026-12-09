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

	// Exact framework types, so CopyTo is the framework's own
	static readonly HashSet<Type> s_frameworkCopyTo =
	[
		typeof( List<> ), typeof( HashSet<> ), typeof( Queue<> ), typeof( Stack<> ), typeof( SortedSet<> ), typeof( LinkedList<> ),
		typeof( Dictionary<,> ), typeof( Dictionary<,>.KeyCollection ), typeof( Dictionary<,>.ValueCollection ),
		typeof( SortedDictionary<,>.KeyCollection ), typeof( SortedDictionary<,>.ValueCollection ), typeof( ImmutableArray<> ),
	];

	// LINQ fills these two with ICollection<T>.CopyTo on an array rented from the shared ArrayPool, which the collection could keep
	static IEnumerable<T> Enumerated<T>( IEnumerable<T> source )
	{
		if ( source is not ICollection<T> || source is T[] )
			return source;

		var type = source.GetType();
		if ( type.IsGenericType && s_frameworkCopyTo.Contains( type.GetGenericTypeDefinition() ) )
			return source;

		return Each( source );
	}

	static IEnumerable<T> Each<T>( IEnumerable<T> source )
	{
		foreach ( var item in source )
			yield return item;
	}
}
