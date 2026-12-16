using System.Reflection;
using Meterly.Core.Common;

namespace Meterly.Tests.Architecture;

/// <summary>
/// Enforces the one architectural rule this project actually cares about.
/// </summary>
/// <remarks>
/// WHY a TEST and not a code review convention: "no Stripe types in Core" is the kind of
/// rule that survives exactly as long as the person who wrote it down. Someone adds a
/// convenience method that takes a Stripe.Subscription because it is right there, the
/// reviewer is busy, and six months later the domain cannot be compiled without an HTTP
/// client. A test fails the build on the commit that breaks it, which is the only moment
/// at which fixing it is cheap.
///
/// WHY it inspects assembly references rather than scanning source for "using Stripe":
/// a string search misses fully-qualified usages (Stripe.Subscription inline), misses
/// types reached through a transitive project reference, and produces false positives on
/// comments — this very file would fail it. The compiled assembly's reference list is the
/// ground truth about what Core actually depends on.
/// </remarks>
public class CoreBoundaryTests
{
    private static readonly Assembly CoreAssembly = typeof(Entity).Assembly;

    [Fact]
    public void Core_does_not_reference_Stripe_net()
    {
        var referenced = CoreAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .Where(name => name is not null)
            .ToList();

        Assert.DoesNotContain("Stripe.net", referenced);
    }

    [Fact]
    public void Core_does_not_reference_EntityFrameworkCore()
    {
        // The same argument as Stripe, for the same reason: data annotations and
        // [Key]/[Column] attributes would make the domain unbuildable without EF, and
        // would quietly make persistence decisions inside the domain. All mapping lives
        // in Meterly.Infrastructure's fluent configurations.
        var referenced = CoreAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToList();

        Assert.DoesNotContain(referenced, name =>
            name is not null && name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
    }

    [Fact]
    public void Core_does_not_reference_AspNetCore()
    {
        var referenced = CoreAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToList();

        Assert.DoesNotContain(referenced, name =>
            name is not null && name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
    }

    [Fact]
    public void No_public_Core_member_exposes_a_Stripe_type()
    {
        // Belt and braces: even without an assembly reference, a Stripe type could in
        // principle arrive through a transitive dependency. This checks the surface area
        // directly — every public method parameter, return type and property on every
        // public type in Core.
        var offenders = new List<string>();

        foreach (var type in CoreAssembly.GetExportedTypes())
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                if (IsStripeType(property.PropertyType))
                {
                    offenders.Add($"{type.FullName}.{property.Name} (property type)");
                }
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (IsStripeType(method.ReturnType))
                {
                    offenders.Add($"{type.FullName}.{method.Name} (return type)");
                }

                offenders.AddRange(
                    from parameter in method.GetParameters()
                    where IsStripeType(parameter.ParameterType)
                    select $"{type.FullName}.{method.Name}({parameter.Name}) (parameter type)");
            }
        }

        Assert.Empty(offenders);
    }

    private static bool IsStripeType(Type type) =>
        type.Namespace?.StartsWith("Stripe", StringComparison.Ordinal) == true;
}
