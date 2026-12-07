// <copyright>
// Copyright by the Spark Development Network
//
// Licensed under the Rock Community License (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
// http://www.rockrms.com/license
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
// </copyright>

using System;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

using Rock.Data;
using Rock.Model;

namespace Rock.Oidc.Configuration
{
    /// <summary>
    /// Builds the Data Protection provider shared by the OpenID Connect server and the
    /// OAuth validation middleware.
    /// </summary>
    internal static class RockOidcDataProtection
    {
        /// <summary>
        /// The application name used to isolate the OIDC payloads. Every node must use the same
        /// value or they will not be able to read each other's codes and tokens.
        /// </summary>
        private const string ApplicationName = "Rock.Oidc";

        /// <summary>
        /// The name of the SQL application lock used while making sure the key ring has a key.
        /// </summary>
        private const string BootstrapLockName = "Rock.Oidc.DataProtection.KeyRing.Bootstrap";

        /// <summary>
        /// Creates the shared Data Protection provider.
        /// </summary>
        /// <returns>The data protection provider.</returns>
        public static IDataProtectionProvider CreateProvider()
        {
            var services = new ServiceCollection();

            services.AddDataProtection()
                .SetApplicationName( ApplicationName )
                .AddKeyManagementOptions( options =>
                {
                    // The key ring XML is encrypted with the Rock data encryption key by the
                    // repository, so no per-machine XML encryptor (such as DPAPI) is set here.
                    // A per-machine encryptor would stop the other nodes from reading the keys.
                    options.XmlRepository = new RockOidcDataProtectionKeyRepository();
                } );

            var provider = services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();

            EnsureKeyRingHasKey( provider );

            return provider;
        }

        /// <summary>
        /// Makes sure a key exists before any node starts issuing codes and tokens.
        /// </summary>
        /// <remarks>
        /// Each node caches its key ring for up to 24 hours and does not reload it when it sees an
        /// unknown key. If several nodes started with an empty key ring at the same time they
        /// would each create their own key and could not read each other's tokens until the cache
        /// expired. Holding a database lock while the first key is created means the first node
        /// creates the key and the others load it.
        /// Later keys are created two days before the current key expires, which gives the other
        /// nodes time to load them, so only the first key needs this.
        /// </remarks>
        /// <param name="provider">The provider.</param>
        private static void EnsureKeyRingHasKey( IDataProtectionProvider provider )
        {
            try
            {
                using ( var rockContext = new RockContext() )
                using ( var transaction = rockContext.Database.BeginTransaction() )
                {
                    RockOidcDataProtectionKeyRepository.AcquireApplicationLock( rockContext, BootstrapLockName );

                    // Loads the key ring, creating and storing a key if there isn't a usable one.
                    provider.CreateProtector( "Rock.Oidc.KeyRingBootstrap" ).Protect( new byte[] { 1 } );

                    transaction.Commit();
                }
            }
            catch ( Exception ex )
            {
                // Not fatal: the key ring is loaded on first use instead.
                ExceptionLogService.LogException( new Exception( "OpenID Connect Server could not initialize the shared Data Protection key ring at startup.", ex ) );
            }
        }
    }
}
