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
using Microsoft.IdentityModel.Tokens;
using Microsoft.Owin;
using Owin;
using Rock.Model;
using Rock.Oidc.Authorization;
using Rock.Oidc.Configuration;
using Rock.Web.Cache;

namespace Rock.Oidc
{
    public static class Startup
    {
        /// <summary>
        /// Method that will be run at Rock Owin startup
        /// </summary>
        /// <param name="app"></param>
        public static void OnStartup( IAppBuilder app )
        {
            /*
	            8/21/2020 - MSB
	            In the future we could modify this to get the settings from a system configuration option to
                allow the clients to change them, but for how they are hard coded.
		
                Reason: Future Development
            */

            var rockOidcSettings = RockOidcSettings.GetDefaultSettings();

            /*
	            9/2/2020 - MSB
	            We need to make sure that the PublicApplicationRoot global attribute is valid and secure
                before we try to start OIDC, because if it isn't all of rock would crash.
		
                Reason: Validation
            */
            var publicApplicationRoot = GlobalAttributesCache.Get().GetValue( "PublicApplicationRoot" );

            if ( publicApplicationRoot.IsNullOrWhiteSpace() )
            {
                ExceptionLogService.LogException( "OpenID Connect Server could not start because no Public Application Root Global Attribute is specified." );
                return;
            }

            if ( !Uri.TryCreate( publicApplicationRoot, UriKind.RelativeOrAbsolute, out var publicApplicationRootUri ) || !publicApplicationRootUri.IsAbsoluteUri )
            {
                ExceptionLogService.LogException( "OpenID Connect Server could not start because the Public Application Root Global Attribute is invalid." );
                return;
            }

            var isSecure = string.Equals( publicApplicationRootUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase );
            if ( !isSecure && !System.Web.Hosting.HostingEnvironment.IsDevelopmentEnvironment )
            {
                ExceptionLogService.LogException( "OpenID Connect Server could not start because the Public Application Root Global Attribute must be https." );
                return;
            }

            /*
                12/7/2026 - SECC

                Both middlewares must use one Data Protection provider whose key ring is shared by
                every node. Without it, each middleware builds its own provider with keys stored on
                the local machine, so in a web farm an authorization code or refresh token issued by
                one node fails with invalid_grant when the next request lands on another node.

                Reason: OIDC logins and token refreshes failing in a web farm (ROCK-9573).
            */
            var dataProtectionProvider = RockOidcDataProtection.CreateProvider();

            app.UseOAuthValidation( options =>
            {
                options.DataProtectionProvider = dataProtectionProvider;
            } );

            app.UseOpenIdConnectServer( options =>
            {
                options.Provider = new AuthorizationProvider();
                options.DataProtectionProvider = dataProtectionProvider;

                options.Issuer = publicApplicationRootUri;

                /*
	                8/21/2020 - MSB
	                In the future we could modify this to get the settings from a system configuration option to
                    allow the clients to change them, but for how they are hard coded.
		
                    Reason: Future Development
                */
                options.AuthorizationEndpointPath = new PathString( Paths.AuthorizePath );
                options.LogoutEndpointPath = new PathString( Paths.LogoutPath );
                options.TokenEndpointPath = new PathString( Paths.TokenPath );
                options.UserinfoEndpointPath = new PathString( Paths.UserInfo );

                options.AccessTokenLifetime = TimeSpan.FromSeconds( rockOidcSettings.AccessTokenLifetime );
                options.IdentityTokenLifetime = TimeSpan.FromSeconds( rockOidcSettings.IdentityTokenLifetime );
                options.RefreshTokenLifetime = TimeSpan.FromSeconds( rockOidcSettings.RefreshTokenLifetime );

                options.ApplicationCanDisplayErrors = System.Web.Hosting.HostingEnvironment.IsDevelopmentEnvironment;
                options.AllowInsecureHttp = !isSecure || System.Web.Hosting.HostingEnvironment.IsDevelopmentEnvironment;

                var rockSigningCredentials = new RockOidcSigningCredentials( rockOidcSettings );

                foreach ( var key in rockSigningCredentials.SigningKeys )
                {
                    options.SigningCredentials.AddKey( new RsaSecurityKey( key ) );
                }
            } );
        }
    }
}