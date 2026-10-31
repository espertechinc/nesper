using System;

using com.espertech.esper.compat;

namespace com.espertech.esper.common.client.artifact
{
    public class DefaultArtifactRepositoryManager : IArtifactRepositoryManager,
        IDisposable
    {
        public DefaultArtifactRepositoryManager(
            TypeResolver parentTypeResolver,
            AssemblyResolver assemblyResolver)
        {
            DefaultRepository = new ArtifactRepositoryAssemblyLoadContext(
                parentTypeResolver,
                assemblyResolver);
        }

        /// <summary>
        /// Clean up and dispose of the repository manager
        /// </summary>
        public void Dispose()
        {
            DefaultRepository.Dispose();
        }

        /// <summary>
        /// The default artifact repository
        /// </summary>
        public IArtifactRepository DefaultRepository { get; }
    }
}
