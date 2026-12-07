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
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Entity;
using System.Linq;
using System.Xml.Linq;

using Microsoft.AspNetCore.DataProtection.Repositories;

using Rock.Data;
using Rock.Model;
using Rock.Security;
using Rock.SystemKey;
using Rock.Web.Cache;

namespace Rock.Oidc.Configuration
{
    /// <summary>
    /// Stores the ASP.NET Data Protection key ring used by the OpenID Connect server in the
    /// Rock database so that every node in a web farm shares the same keys.
    /// </summary>
    /// <remarks>
    /// The OIDC server encrypts authorization codes, refresh tokens and access tokens with
    /// ASP.NET Data Protection. Without a shared key ring each node generates its own keys, so a
    /// code or token issued by one node can not be read by another node and the client gets an
    /// invalid_grant error. The keys are kept in a system setting, encrypted with the Rock data
    /// encryption key, and are always read straight from the database (not from cache) so that a
    /// key written by one node is seen by the others.
    /// </remarks>
    internal class RockOidcDataProtectionKeyRepository : IXmlRepository
    {
        private const string RootElementName = "keyRing";

        /// <summary>
        /// The name of the SQL application lock that serializes writes to the key ring.
        /// </summary>
        private const string StoreLockName = "Rock.Oidc.DataProtection.KeyRing.Store";

        /// <inheritdoc/>
        public IReadOnlyCollection<XElement> GetAllElements()
        {
            using ( var rockContext = new RockContext() )
            {
                var root = ReadKeyRing( rockContext );

                return new ReadOnlyCollection<XElement>( root.Elements().Select( e => new XElement( e ) ).ToList() );
            }
        }

        /// <inheritdoc/>
        public void StoreElement( XElement element, string friendlyName )
        {
            if ( element == null )
            {
                throw new ArgumentNullException( nameof( element ) );
            }

            using ( var rockContext = new RockContext() )
            {
                /*
                    12/7/2026 - SECC

                    Use WrapTransaction instead of Database.BeginTransaction() so that Rock clears
                    the attribute and system settings caches after the commit instead of before it.

                    Reason: Avoid caching the old value while the write is not yet committed.
                */
                rockContext.WrapTransaction( () =>
                {
                    // Read-modify-write, so make sure two nodes can't write at the same time and lose a key.
                    AcquireApplicationLock( rockContext, StoreLockName );

                    var attributeService = new AttributeService( rockContext );
                    var attribute = attributeService.GetSystemSetting( SystemSetting.OPEN_ID_CONNECT_DATA_PROTECTION_KEYS );

                    var root = ParseKeyRing( attribute?.DefaultValue );
                    root.Add( new XElement( element ) );

                    var encryptedValue = Encryption.EncryptString( root.ToString( SaveOptions.DisableFormatting ) );

                    if ( attribute == null )
                    {
                        attribute = new Rock.Model.Attribute
                        {
                            FieldTypeId = FieldTypeCache.Get( new Guid( SystemGuid.FieldType.TEXT ) ).Id,
                            EntityTypeQualifierColumn = Rock.Model.Attribute.SYSTEM_SETTING_QUALIFIER,
                            EntityTypeQualifierValue = string.Empty,
                            Key = SystemSetting.OPEN_ID_CONNECT_DATA_PROTECTION_KEYS,
                            Name = SystemSetting.OPEN_ID_CONNECT_DATA_PROTECTION_KEYS.SplitCase(),
                            DefaultValue = encryptedValue,
                            Guid = Guid.NewGuid()
                        };

                        attributeService.Add( attribute );
                    }
                    else
                    {
                        attribute.DefaultValue = encryptedValue;
                    }

                    // SaveChanges returns 0 without throwing when a pre-save workflow trigger cancels the save.
                    if ( rockContext.SaveChanges() == 0 )
                    {
                        throw new InvalidOperationException( $"The '{SystemSetting.OPEN_ID_CONNECT_DATA_PROTECTION_KEYS}' system setting was not saved." );
                    }
                } );
            }
        }

        /// <summary>
        /// Acquires an exclusive SQL application lock that is held until the current
        /// transaction on <paramref name="rockContext"/> ends.
        /// </summary>
        /// <param name="rockContext">The rock context, which must have an open transaction.</param>
        /// <param name="lockName">Name of the lock.</param>
        internal static void AcquireApplicationLock( RockContext rockContext, string lockName )
        {
            // The lock timeout must stay below the 30 second SQL command timeout. Otherwise the
            // command times out first and the result check below never sees the lock timeout.
            var result = rockContext.Database.SqlQuery<int>(
                @"DECLARE @Result INT;
EXEC @Result = sp_getapplock @Resource = @LockName, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
SELECT @Result;",
                new System.Data.SqlClient.SqlParameter( "@LockName", lockName ) ).Single();

            if ( result < 0 )
            {
                throw new InvalidOperationException( $"Could not acquire the '{lockName}' application lock (sp_getapplock returned {result})." );
            }
        }

        /// <summary>
        /// Reads the key ring from the database, bypassing the system settings cache.
        /// </summary>
        private static XElement ReadKeyRing( RockContext rockContext )
        {
            var value = new AttributeService( rockContext ).GetSystemSettingValue( SystemSetting.OPEN_ID_CONNECT_DATA_PROTECTION_KEYS );

            return ParseKeyRing( value );
        }

        /// <summary>
        /// Decrypts and parses a stored key ring value.
        /// </summary>
        private static XElement ParseKeyRing( string encryptedValue )
        {
            if ( encryptedValue.IsNullOrWhiteSpace() )
            {
                return new XElement( RootElementName );
            }

            var xml = Encryption.DecryptString( encryptedValue );

            /*
                12/7/2026 - SECC

                Don't treat a value we can't decrypt as an empty key ring. Doing that would make
                StoreElement overwrite the existing keys, which would sign every user out of every
                OIDC client. Fail loudly instead so the data encryption key can be fixed.

                Reason: Avoid silently destroying the shared key ring.
            */
            if ( xml.IsNullOrWhiteSpace() )
            {
                throw new InvalidOperationException( $"The '{SystemSetting.OPEN_ID_CONNECT_DATA_PROTECTION_KEYS}' system setting could not be decrypted. Check that every node uses the same DataEncryptionKey. If the key that encrypted it is gone (for example in a database restored to another environment), delete this system setting and restart Rock to create a new key ring. Every OIDC client will have to sign in again." );
            }

            return XElement.Parse( xml );
        }
    }
}
