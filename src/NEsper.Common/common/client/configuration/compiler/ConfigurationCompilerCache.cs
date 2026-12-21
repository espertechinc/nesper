///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

namespace com.espertech.esper.common.client.configuration.compiler
{
    /// <summary>
    ///     Settings of the compile cache, which reuses an earlier compile of the same input whose recorded
    ///     dependencies still match.  The cache is off by default, and when it is on it needs a directory: there is
    ///     no implicit default directory.  This is a NEsper addition; Java Esper has no compile cache.
    /// </summary>
    public class ConfigurationCompilerCache
    {
        /// <summary>
        ///     Returns or sets whether the compile cache is on.  The default is off.
        /// </summary>
        /// <value>true to serve compiles from the cache directory and store them there</value>
        public bool Enabled { get; set; }

        /// <summary>
        ///     Returns or sets the directory that holds the cache entries.  Required when the cache is on; the
        ///     compile fails with an error when the cache is on and no directory is set.
        /// </summary>
        /// <value>cache directory</value>
        public string Directory { get; set; }
    }
} // end of namespace
