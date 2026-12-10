using System.ComponentModel;

namespace Sandbox.Internal.Scripting;

// The catalog lists these for scripts in place of the Enumerable overloads the access rules block, as the
// compiler redirects them for game code. Its own namespace, so importing Sandbox.Internal doesn't make LINQ ambiguous
[EditorBrowsable( EditorBrowsableState.Never )]
public static class ScriptLinqExtensions
{
	public static IEnumerable<TSource> Concat<TSource>( this IEnumerable<TSource> first, IEnumerable<TSource> second ) => first.SafeConcat( second );

	public static IEnumerable<TResult> SelectMany<TSource, TResult>( this IEnumerable<TSource> source, Func<TSource, IEnumerable<TResult>> selector ) => source.SafeSelectMany( selector );

	public static IEnumerable<TResult> OfType<TResult>( this System.Collections.IEnumerable source ) => source.SafeOfType<TResult>();
}
