namespace com.espertech.esper.common.client.artifact
{
    public interface IArtifactRepositoryManager
    {
        /// <summary>
        /// Returns the default repository
        /// </summary>
        IArtifactRepository DefaultRepository { get; }
    }
}
