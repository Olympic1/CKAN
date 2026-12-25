#if NET5_0_OR_GREATER

using System.Linq;

using NUnit.Framework;

using CKAN;

namespace Tests.Core
{
    [TestFixture]
    public class AssemblyPreloaderTests
    {
        [Test]
        public void LoadReferences_Core_LoadsDirectAndIndirectReferences()
        {
            // Act
            var names = AssemblyPreloader.LoadReferences(typeof(CkanModule).Assembly)
                                         .Select(a => a.GetName().Name)
                                         .ToArray();

            // Assert
            Assert.Multiple(() =>
            {
                CollectionAssert.AllItemsAreUnique(names);
                // Referenced by Core, used for the first time when installing
                CollectionAssert.Contains(names, "System.IO.FileSystem.DriveInfo");
                // Only referenced by other assemblies
                CollectionAssert.Contains(names, "System.Private.CoreLib");
            });
        }
    }
}

#endif
