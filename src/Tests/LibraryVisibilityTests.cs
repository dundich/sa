using System.Reflection;
using System.Runtime.CompilerServices;

namespace Sa.Testing;

public sealed class LibraryVisibilityTests
{
    [Fact]
    public void ReferencedLibraries_GrantInternalAccessOnlyToTests()
    {
        foreach (var reference in typeof(LibraryVisibilityTests).Assembly.GetReferencedAssemblies())
        {
            if (reference.Name?.StartsWith("Sa.", StringComparison.Ordinal) != true) continue;

            var library = Assembly.Load(reference);
            foreach (var friend in library.GetCustomAttributes<InternalsVisibleToAttribute>())
            {
                var name = new AssemblyName(friend.AssemblyName).Name;
                Assert.True(name?.EndsWith("Tests", StringComparison.Ordinal) == true,
                    $"{reference.Name} grants internal access to {name}.");
            }
        }
    }
}
