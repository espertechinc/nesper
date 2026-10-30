namespace com.espertech.esper.common.client.artifact
{
    public interface IArtifactRepositoryManager
    {
        /// <summary>
        /// Returns the default repository
        /// </summary>
        IArtifactRepository DefaultRepository { get; }

        /// <summary>
        /// Returns a named repository (based on deployment)
        /// </summary>
        /// <param name="deploymentId"></param>
        /// <param name="createIfMissing">create the repository if it is missing</param>
        IArtifactRepository GetArtifactRepository(
            string deploymentId,
            bool createIfMissing = false);

        /// <summary>
        /// Creates a repository that is not registered with the manager.  The caller owns it and disposes it (which
        /// unloads its assemblies) once they are no longer used.
        /// </summary>
        /// <param name="name">name of the repository, used to name its load context</param>
        IArtifactRepository CreateArtifactRepository(string name);

        /// <summary>
        /// Deletes (and unloads) the named repository.
        /// </summary>
        /// <param name="deploymentId"></param>
        void RemoveArtifactRepository(string deploymentId);
    }
}