using System.Collections.Generic;

using com.espertech.esper.runtime.client;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    public struct DeployerRolloutArgs
    {
        public int CurrentStatementId;
        public ICollection<EPDeploymentRolloutCompiled> ItemsProvided;
        public EPRuntimeSPI Runtime;
    }
}