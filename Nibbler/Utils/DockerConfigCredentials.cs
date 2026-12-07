using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nibbler.Utils
{
    public class DockerConfigCredentials 
    {
        public const string UsernameKey = "username";
        public const string PasswordKey = "password";
        public const string AuthKey = "auth";
        public const string IdentityTokenKey = "identitytoken";

        private const string TokenUserName = "<token>";

        private readonly Lazy<DockerConfig> _config;

        protected DockerConfigCredentials() : this(null)
        {
        }

        public DockerConfigCredentials(string dockerConfigFile)
        {
            _config = new(() => ReadConfig(dockerConfigFile));
        }

        internal bool TryGetTokenEndpoint(string registry, out string endpoint)
        {
            endpoint = null;
            return _config.Value?.nibblerTokenEndpoints?.TryGetValue(registry, out endpoint) == true;
        }

        public virtual Dictionary<string, string> GetCredentials(string registry)
        {
            return GetDockerConfigAuth(registry, _config.Value);
        }

        private static DockerConfig ReadConfig(string dockerConfigFile)
        {
            var configPath = dockerConfigFile;
            if (string.IsNullOrEmpty(configPath))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                configPath = $"{home}/.docker/config.json";
            }

            try
            {
                var dockerConfigJson = File.ReadAllText(configPath);
                return JsonSerializer.Deserialize(dockerConfigJson, JsonContext.Default.DockerConfig)
                    ?? throw new JsonException("Expected a Docker config object.");
            }
            catch (IOException ex) when (string.IsNullOrEmpty(dockerConfigFile) && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex)
            {
                throw new Exception($"Could not load docker config \"{configPath}\"", ex);
            }
        }

        private static Dictionary<string, string> GetDockerConfigAuth(string registry, DockerConfig config)
        {
            if (config?.auths == null)
                return null;

            if (config.auths.TryGetValue(registry, out var auth))
            {
                if (IsEmptyAuth(auth) && config.credsStore != null)
                {
                    var creds = GetCredentialFromHelper(config.credsStore, registry);
                    if (creds != null)
                    {
                        if (creds.Username.Equals(TokenUserName))
                        {
                            return new()
                            {
                                [DockerConfigCredentials.IdentityTokenKey] = creds.Secret,
                            };
                        }
                        else
                        {
                            return new()
                            {
                                [DockerConfigCredentials.UsernameKey] = creds.Username,
                                [DockerConfigCredentials.PasswordKey] = creds.Secret,
                            };
                        }
                    }
                }

                return auth;
            }
            else if (registry == "registry.hub.docker.com")
            {
                return GetDockerConfigAuth("https://index.docker.io/v1/", config);
            }

            return null;
        }

        private static bool IsEmptyAuth(Dictionary<string, string> auth)
        {
            return !auth.ContainsKey("auth") && !auth.ContainsKey("username") && !auth.ContainsKey("password") && !auth.ContainsKey("identitytoken");
        }

        private static CredentialHelperResult GetCredentialFromHelper(string helper, string key)
        {
            var startInfo = new ProcessStartInfo($"docker-credential-{helper}", "get")
            {
                RedirectStandardError = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };

            try
            {
                using (var process = Process.Start(startInfo))
                {
                    process.StandardInput.WriteLine(key);
                    process.StandardInput.Close();
                    process.WaitForExit();

                    var resp = process.StandardOutput.ReadToEnd();
                    return JsonSerializer.Deserialize(resp, JsonContext.Default.CredentialHelperResult);
                }
            }
            catch
            {
                return null;
            }
        }

        public class DockerConfig
        {
            public Dictionary<string, Dictionary<string, string>> auths { get; set; }
            public string credsStore { get; set; }
            [JsonInclude]
            internal Dictionary<string, string> nibblerTokenEndpoints { get; set; }
        }

        public class CredentialHelperResult
        {
            public string ServerURL { get; set; }
            public string Username { get; set; }
            public string Secret { get; set; }
        }
    }
}
