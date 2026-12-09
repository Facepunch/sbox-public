using System;

namespace HotloadTests;

/// <summary>
/// Called by fixtures that need code from an assembly that isn't swapped by the hotload.
/// </summary>
public static class NonSwappedHelpers
{
	/// <summary>
	/// A generic method in a non-swapped assembly, returning a lambda that captures a value of a swapped type.
	/// </summary>
	public static Func<T, bool> GenericMethod<T>( T arg )
	{
		return t => Equals( t, arg );
	}

	/// <summary>
	/// A lambda declared in a non-swapped assembly.
	/// </summary>
	public static Func<int, int> Identity { get; } = x => x;
}

/// <summary>
/// A non-swapped base type with state that must only ever have one owner, like a native handle.
/// </summary>
public class NonSwappedOwner
{
	public int Handle;
	public object Resource;
}

/// <summary>
/// As <see cref="NonSwappedOwner"/>, but replaced because its type argument is swapped.
/// </summary>
public class NonSwappedOwner<T>
{
	public int Handle;
	public T Value;
}
