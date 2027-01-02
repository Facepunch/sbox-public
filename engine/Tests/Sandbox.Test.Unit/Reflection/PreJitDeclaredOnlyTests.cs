using System.Linq;
using System.Reflection;
using Sandbox;
using Sandbox.Engine;

namespace ReflectionTests;

[TestClass]
public class PreJitDeclaredOnlyTests
{
	class BaseSample
	{
		public void BaseMethod() { }
	}

	sealed class DerivedSample : BaseSample
	{
		static DerivedSample() { }
		public DerivedSample() { }
		public void DerivedMethod() { }
	}

	[TestMethod]
	public void PreJitBindingFlagsUseDeclaredOnlyToAvoidInheritedDuplicates()
	{
		Assert.IsTrue( ReflectionUtility.PreJitBindingFlags.HasFlag( BindingFlags.DeclaredOnly ) );

		var derivedMethods = typeof( DerivedSample ).GetMethods( ReflectionUtility.PreJitBindingFlags );
		Assert.IsTrue( derivedMethods.Any( m => m.Name == nameof( DerivedSample.DerivedMethod ) ) );
		Assert.IsFalse( derivedMethods.Any( m => m.Name == nameof( BaseSample.BaseMethod ) ) );
		Assert.IsFalse( derivedMethods.Any( m => m.DeclaringType == typeof( object ) ) );

		var derivedCtors = typeof( DerivedSample ).GetConstructors( ReflectionUtility.PreJitBindingFlags );
		Assert.AreEqual( 2, derivedCtors.Length );
	}

	[TestMethod]
	public void DeclaredOnlyEliminatesInheritedDuplicatesAcrossEngineAssemblies()
	{
		const BindingFlags legacyFlags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

		Assembly[] assemblies =
		[
			typeof( GameInstanceDll ).Assembly,
			typeof( Vector3 ).Assembly,
			typeof( Bootstrap ).Assembly,
		];

		var legacyCount = assemblies.Sum( asm => CountTargets( asm, legacyFlags ) );
		var declaredCount = assemblies.Sum( asm => CountTargets( asm, ReflectionUtility.PreJitBindingFlags ) );

		Assert.IsTrue( legacyCount > 100_000, $"Expected >100k legacy PrepareMethod calls, got {legacyCount}." );
		Assert.IsTrue( declaredCount < legacyCount / 2, $"Expected DeclaredOnly to cut PrepareMethod calls by >50%, got {declaredCount} vs {legacyCount}." );
		Assert.IsTrue( declaredCount > 40_000, $"Expected >40k declared PrepareMethod targets, got {declaredCount}." );
	}

	static int CountTargets( Assembly asm, BindingFlags flags )
	{
		var count = 0;
		foreach ( var t in asm.GetTypes() )
		{
			if ( t.IsGenericTypeDefinition || t.BaseType == typeof( System.MulticastDelegate ) )
				continue;

			foreach ( var method in t.GetMethods( flags ) )
			{
				if ( method.IsAbstract || method.ContainsGenericParameters ) continue;
				if ( (method.Attributes & MethodAttributes.PinvokeImpl) != 0 ) continue;
				count++;
			}

			foreach ( var ctor in t.GetConstructors( flags ) )
			{
				if ( ctor.ContainsGenericParameters ) continue;
				count++;
			}
		}

		return count;
	}
}
