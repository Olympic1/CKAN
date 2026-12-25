#if NET5_0_OR_GREATER

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;

using log4net;

namespace CKAN
{
    /// <summary>
    /// Loads all of our assemblies up front instead of on first use.
    ///
    /// The self-contained single file build reads assemblies from the EXE as they're needed.
    /// If the EXE is moved or renamed while CKAN is running, then any assembly that hasn't been
    /// loaded yet throws a FileNotFoundException, and the runtime remembers that failure till exit.
    /// </summary>
    public static class AssemblyPreloader
    {
        /// <summary>
        /// Load the entry assembly's references in the background,
        /// so the user doesn't have to wait for it
        /// </summary>
        public static void Start()
        {
            if (Assembly.GetEntryAssembly() is Assembly entry)
            {
                new Thread(() => LoadReferences(entry))
                {
                    Name         = nameof(AssemblyPreloader),
                    // Don't keep the process alive for this
                    IsBackground = true,
                    Priority     = ThreadPriority.BelowNormal,
                }.Start();
            }
        }

        /// <summary>
        /// Load everything the given assembly references, directly or indirectly
        /// </summary>
        /// <param name="root">The assembly to start from</param>
        /// <returns>The assemblies that are loaded, including the root</returns>
        internal static IReadOnlyCollection<Assembly> LoadReferences(Assembly root)
        {
            var loaded  = new HashSet<Assembly> { root };
            var names   = new HashSet<string>();
            var pending = new Queue<Assembly>();
            pending.Enqueue(root);
            while (pending.TryDequeue(out Assembly? assembly))
            {
                foreach (var name in assembly.GetReferencedAssemblies())
                {
                    if (names.Add(name.FullName)
                        && TryLoad(name) is Assembly reference
                        && loaded.Add(reference))
                    {
                        pending.Enqueue(reference);
                    }
                }
            }
            log.DebugFormat("Preloaded {0} assemblies", loaded.Count);
            return loaded;
        }

        private static Assembly? TryLoad(AssemblyName name)
        {
            try
            {
                return Assembly.Load(name);
            }
            catch (Exception exc) when (exc is IOException or BadImageFormatException)
            {
                // Some libraries have references that aren't available in every build,
                // which is only a problem if something tries to use them
                log.DebugFormat("Could not preload {0}: {1}", name.FullName, exc.Message);
                return null;
            }
        }

        private static readonly ILog log = LogManager.GetLogger(typeof(AssemblyPreloader));
    }
}

#endif
