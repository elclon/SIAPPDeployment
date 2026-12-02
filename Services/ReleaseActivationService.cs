using System;
using System.Text;
using System.Threading.Tasks;
using Renci.SshNet;
using SIAPPDeployment.Configuration;
using SIAPPDeployment.Models;
using SIAPPDeployment.Utilities;

namespace SIAPPDeployment.Services
{
    public interface IReleaseActivationService
    {
        Task<StepResult> ActivateReleaseAsync(DeploymentInfo info, string password);
        Task<StepResult> RollbackReleaseAsync(string previousVersion, string password);
        Task<StepResult> RollbackToPathsAsync(string? backendPath, string? frontendPath, string password);
    }

    public class ReleaseActivationService : IReleaseActivationService
    {
        private readonly ServerSettings _settings;

        public ReleaseActivationService(DeploymentSettings settings)
        {
            _settings = settings.Server;
        }

        public async Task<StepResult> ActivateReleaseAsync(DeploymentInfo info, string password)
        {
            var startTime = DateTime.Now;
            var result = new StepResult
            {
                StepNumber = 5,
                StepName = "Activando nueva versión"
            };

            if (info.IsDryRun)
            {
                ConsoleHelper.PrintStepSkipped("[SIMULACIÓN] Activación atómica en IIS omitida.");
                result.Success = true;
                result.Duration = TimeSpan.Zero;
                return result;
            }

            if (string.IsNullOrWhiteSpace(_settings.BackendIisSiteName) &&
                string.IsNullOrWhiteSpace(_settings.FrontendIisSiteName))
            {
                result.Success = false;
                result.ErrorMessage = "No se configuró BackendIisSiteName ni FrontendIisSiteName en appsettings.json.";
                ConsoleHelper.PrintStepFailed(result.ErrorMessage);
                return result;
            }

            try
            {
                using var ssh = CreateSshClient(password);
                await Task.Run(() => ssh.Connect());

                string remoteReleaseDir = $"{_settings.ReleasesPath}\\{info.Version}".Replace("/", "\\");
                string remoteZip = info.RemoteZipPath.Replace("/", "\\");
                string sharedLogsPath = (_settings.SharedLogsPath ?? string.Empty).Replace("/", "\\");
                info.RemoteReleaseFolder = remoteReleaseDir;

                string psScript = BuildAtomicActivationScript(
                    remoteZip,
                    remoteReleaseDir,
                    sharedLogsPath,
                    _settings.BackendIisSiteName,
                    _settings.BackendAppPoolName,
                    _settings.FrontendIisSiteName,
                    _settings.FrontendAppPoolName);

                var cmdResult = await ExecutePowerShellAsync(ssh, psScript);
                ssh.Disconnect();

                if (cmdResult.ExitStatus != 0)
                {
                    string errorDetail = !string.IsNullOrWhiteSpace(cmdResult.Error)
                        ? cmdResult.Error.Trim()
                        : cmdResult.Result.Trim();

                    result.Success = false;
                    result.ErrorMessage = $"Error en la activación atómica de IIS: {errorDetail}";
                    ConsoleHelper.PrintStepFailed(result.ErrorMessage);
                    return result;
                }

                // Parsear rutas previas para habilitar rollback instantáneo si falla el Health Check
                string output = cmdResult.Result ?? string.Empty;
                foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (rawLine.StartsWith("PREV_BACKEND:", StringComparison.OrdinalIgnoreCase))
                    {
                        info.PreviousBackendPath = rawLine["PREV_BACKEND:".Length..].Trim();
                    }
                    else if (rawLine.StartsWith("PREV_FRONTEND:", StringComparison.OrdinalIgnoreCase))
                    {
                        info.PreviousFrontendPath = rawLine["PREV_FRONTEND:".Length..].Trim();
                    }
                }

                result.Success = true;
                result.Duration = DateTime.Now - startTime;
                ConsoleHelper.PrintStepSuccess($"Release {info.Version} activado atómicamente en IIS ({remoteReleaseDir}).");
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"Error en la activación de release: {ex.Message}";
                ConsoleHelper.PrintStepFailed(result.ErrorMessage);
                return result;
            }
        }

        public async Task<StepResult> RollbackReleaseAsync(string previousVersion, string password)
        {
            string remoteReleaseDir = $"{_settings.ReleasesPath}\\{previousVersion}".Replace("/", "\\");
            string? backendPath = !string.IsNullOrWhiteSpace(_settings.BackendIisSiteName)
                ? $"{remoteReleaseDir}\\backend"
                : null;
            string? frontendPath = !string.IsNullOrWhiteSpace(_settings.FrontendIisSiteName)
                ? $"{remoteReleaseDir}\\frontend"
                : null;

            return await RollbackToPathsAsync(backendPath, frontendPath, password);
        }

        public async Task<StepResult> RollbackToPathsAsync(string? backendPath, string? frontendPath, string password)
        {
            var startTime = DateTime.Now;
            var result = new StepResult { StepName = "Rollback de versión" };

            if (string.IsNullOrWhiteSpace(backendPath) && string.IsNullOrWhiteSpace(frontendPath))
            {
                result.Success = false;
                result.ErrorMessage = "No se proporcionaron rutas previas de IIS para ejecutar el rollback.";
                return result;
            }

            try
            {
                using var ssh = CreateSshClient(password);
                await Task.Run(() => ssh.Connect());

                string psScript = BuildSwitchOnlyScript(
                    _settings.BackendIisSiteName,
                    _settings.BackendAppPoolName,
                    backendPath ?? string.Empty,
                    _settings.FrontendIisSiteName,
                    _settings.FrontendAppPoolName,
                    frontendPath ?? string.Empty);

                var cmdResult = await ExecutePowerShellAsync(ssh, psScript);
                ssh.Disconnect();

                if (cmdResult.ExitStatus != 0)
                {
                    string errorDetail = !string.IsNullOrWhiteSpace(cmdResult.Error)
                        ? cmdResult.Error.Trim()
                        : cmdResult.Result.Trim();

                    result.Success = false;
                    result.ErrorMessage = $"Error durante el rollback en IIS: {errorDetail}";
                    return result;
                }

                result.Success = true;
                result.Duration = DateTime.Now - startTime;
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = ex.Message;
                return result;
            }
        }

        private SshClient CreateSshClient(string password)
        {
            var connectionInfo = new ConnectionInfo(
                _settings.Host,
                _settings.Port,
                _settings.Username,
                new PasswordAuthenticationMethod(_settings.Username, password)
            );
            return new SshClient(connectionInfo);
        }

        private static string EscapePsSingleQuoted(string value)
        {
            return (value ?? string.Empty).Replace("'", "''");
        }

        private static string BuildAtomicActivationScript(
            string remoteZip,
            string remoteReleaseDir,
            string sharedLogsPath,
            string backendSite,
            string backendPool,
            string frontendSite,
            string frontendPool)
        {
            return $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Import-Module WebAdministration

$remoteZip = '{EscapePsSingleQuoted(remoteZip)}'
$releaseDir = '{EscapePsSingleQuoted(remoteReleaseDir)}'
$sharedLogs = '{EscapePsSingleQuoted(sharedLogsPath)}'
$backendSite = '{EscapePsSingleQuoted(backendSite)}'
$backendPool = '{EscapePsSingleQuoted(backendPool)}'
$frontendSite = '{EscapePsSingleQuoted(frontendSite)}'
$frontendPool = '{EscapePsSingleQuoted(frontendPool)}'

function Ensure-IisSiteAndPoolRunning([string]$siteName, [string]$poolName) {{
    $poolState = (Get-WebAppPoolState -Name $poolName).Value
    if ($poolState -eq 'Started') {{
        Restart-WebAppPool -Name $poolName
    }} elseif ($poolState -eq 'Stopped') {{
        Start-WebAppPool -Name $poolName
    }} elseif ($poolState -eq 'Stopping') {{
        Start-Sleep -Seconds 2
        if ((Get-WebAppPoolState -Name $poolName).Value -eq 'Stopped') {{
            Start-WebAppPool -Name $poolName
        }}
    }}

    if ((Get-Website -Name $siteName).State -ne 'Started') {{
        Start-Website -Name $siteName
    }}
}}

function Remove-DirectorySafely([string]$dirPath) {{
    if (-not (Test-Path -LiteralPath $dirPath)) {{ return }}
    $stack = New-Object System.Collections.Generic.Stack[string]
    $stack.Push($dirPath)
    while ($stack.Count -gt 0) {{
        $curr = $stack.Pop()
        foreach ($sub in [System.IO.Directory]::GetDirectories($curr)) {{
            $attrs = [System.IO.File]::GetAttributes($sub)
            if ($attrs -band [System.IO.FileAttributes]::ReparsePoint) {{
                [System.IO.Directory]::Delete($sub)
            }} else {{
                $stack.Push($sub)
            }}
        }}
    }}
    Remove-Item -LiteralPath $dirPath -Recurse -Force
}}

# 1. Validar que existan el ZIP y los sitios IIS antes de tocar nada
if (-not (Test-Path -LiteralPath $remoteZip)) {{
    throw ""No se encontró el archivo ZIP en el servidor: $remoteZip""
}}
if ($backendSite -and -not (Test-Path ""IIS:\Sites\$backendSite"")) {{
    throw ""El sitio IIS de Backend '$backendSite' no existe.""
}}
if ($frontendSite -and -not (Test-Path ""IIS:\Sites\$frontendSite"")) {{
    throw ""El sitio IIS de Frontend '$frontendSite' no existe.""
}}

# 2. Descomprimir en carpeta nueva e inmutable del release
Remove-DirectorySafely $releaseDir
Expand-Archive -LiteralPath $remoteZip -DestinationPath $releaseDir -Force

$backendTarget = Join-Path $releaseDir 'backend'
$frontendTarget = Join-Path $releaseDir 'frontend'

# 3. Validar integridad mínima del paquete descomprimido antes de tocar IIS
if ($backendSite) {{
    if (-not (Test-Path -LiteralPath (Join-Path $backendTarget 'SIAPPServer.dll'))) {{
        throw ""Paquete inválido: no se encontró SIAPPServer.dll en $backendTarget""
    }}
    if (-not (Test-Path -LiteralPath (Join-Path $backendTarget 'web.config'))) {{
        throw ""Paquete inválido: no se encontró web.config en $backendTarget""
    }}
}}
if ($frontendSite) {{
    if (-not (Test-Path -LiteralPath (Join-Path $frontendTarget 'index.html'))) {{
        throw ""Paquete inválido: no se encontró index.html en $frontendTarget""
    }}
    if (-not (Test-Path -LiteralPath (Join-Path $frontendTarget 'web.config'))) {{
        throw ""Paquete inválido: no se encontró web.config en $frontendTarget""
    }}
}}

# 4. Asegurar permisos de lectura para IIS (*S-1-5-32-568 = IIS_IUSRS) y enlazar carpeta persistente de logs
& icacls $releaseDir /grant '*S-1-5-32-568:(OI)(CI)RX' /Q | Out-Null

if ($backendSite -and $sharedLogs) {{
    if (-not (Test-Path -LiteralPath $sharedLogs)) {{
        New-Item -ItemType Directory -Force -Path $sharedLogs | Out-Null
    }}
    & icacls $sharedLogs /grant '*S-1-5-32-568:(OI)(CI)M' /Q | Out-Null

    $logsLink = Join-Path $backendTarget 'logs'
    if (Test-Path -LiteralPath $logsLink) {{
        $existingLogs = Get-Item -LiteralPath $logsLink -Force
        if ($existingLogs.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {{
            [System.IO.Directory]::Delete($logsLink)
        }} else {{
            Remove-Item -LiteralPath $logsLink -Recurse -Force
        }}
    }}
    New-Item -ItemType Junction -Path $logsLink -Target $sharedLogs | Out-Null
}}

# 5. Capturar rutas actuales en IIS para permitir rollback instantáneo
$prevBackendPath = ''
$prevFrontendPath = ''
if ($backendSite) {{
    $bSiteObj = Get-Item ""IIS:\Sites\$backendSite""
    $prevBackendPath = [string]$bSiteObj.physicalPath
    if (-not $backendPool) {{ $backendPool = [string]$bSiteObj.applicationPool }}
}}
if ($frontendSite) {{
    $fSiteObj = Get-Item ""IIS:\Sites\$frontendSite""
    $prevFrontendPath = [string]$fSiteObj.physicalPath
    if (-not $frontendPool) {{ $frontendPool = [string]$fSiteObj.applicationPool }}
}}

# 6. Cambio atómico de physicalPath en IIS + reciclaje solapado (cero bloqueos de DLLs)
$backendSwitched = $false
$frontendSwitched = $false

try {{
    if ($backendSite) {{
        Set-ItemProperty ""IIS:\Sites\$backendSite"" -Name physicalPath -Value $backendTarget
        $backendSwitched = $true
        Ensure-IisSiteAndPoolRunning $backendSite $backendPool
    }}

    if ($frontendSite) {{
        Set-ItemProperty ""IIS:\Sites\$frontendSite"" -Name physicalPath -Value $frontendTarget
        $frontendSwitched = $true
        Ensure-IisSiteAndPoolRunning $frontendSite $frontendPool
    }}
}} catch {{
    $switchError = $_.Exception.Message
    if ($backendSwitched -and $prevBackendPath) {{
        try {{
            Set-ItemProperty ""IIS:\Sites\$backendSite"" -Name physicalPath -Value $prevBackendPath
            Ensure-IisSiteAndPoolRunning $backendSite $backendPool
        }} catch {{ }}
    }}
    if ($frontendSwitched -and $prevFrontendPath) {{
        try {{
            Set-ItemProperty ""IIS:\Sites\$frontendSite"" -Name physicalPath -Value $prevFrontendPath
            Ensure-IisSiteAndPoolRunning $frontendSite $frontendPool
        }} catch {{ }}
    }}
    throw $switchError
}}

Write-Output ""PREV_BACKEND:$prevBackendPath""
Write-Output ""PREV_FRONTEND:$prevFrontendPath""
";
        }

        private static string BuildSwitchOnlyScript(
            string backendSite,
            string backendPool,
            string backendPath,
            string frontendSite,
            string frontendPool,
            string frontendPath)
        {
            return $@"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Import-Module WebAdministration

$backendSite = '{EscapePsSingleQuoted(backendSite)}'
$backendPool = '{EscapePsSingleQuoted(backendPool)}'
$backendPath = '{EscapePsSingleQuoted(backendPath)}'
$frontendSite = '{EscapePsSingleQuoted(frontendSite)}'
$frontendPool = '{EscapePsSingleQuoted(frontendPool)}'
$frontendPath = '{EscapePsSingleQuoted(frontendPath)}'

function Ensure-IisSiteAndPoolRunning([string]$siteName, [string]$poolName) {{
    $poolState = (Get-WebAppPoolState -Name $poolName).Value
    if ($poolState -eq 'Started') {{
        Restart-WebAppPool -Name $poolName
    }} elseif ($poolState -eq 'Stopped') {{
        Start-WebAppPool -Name $poolName
    }} elseif ($poolState -eq 'Stopping') {{
        Start-Sleep -Seconds 2
        if ((Get-WebAppPoolState -Name $poolName).Value -eq 'Stopped') {{
            Start-WebAppPool -Name $poolName
        }}
    }}

    if ((Get-Website -Name $siteName).State -ne 'Started') {{
        Start-Website -Name $siteName
    }}
}}

if ($backendSite -and $backendPath) {{
    if (-not (Test-Path -LiteralPath $backendPath)) {{
        throw ""La ruta de rollback para Backend no existe: $backendPath""
    }}
    $bSiteObj = Get-Item ""IIS:\Sites\$backendSite""
    if (-not $backendPool) {{ $backendPool = [string]$bSiteObj.applicationPool }}
    Set-ItemProperty ""IIS:\Sites\$backendSite"" -Name physicalPath -Value $backendPath
    Ensure-IisSiteAndPoolRunning $backendSite $backendPool
}}

if ($frontendSite -and $frontendPath) {{
    if (-not (Test-Path -LiteralPath $frontendPath)) {{
        throw ""La ruta de rollback para Frontend no existe: $frontendPath""
    }}
    $fSiteObj = Get-Item ""IIS:\Sites\$frontendSite""
    if (-not $frontendPool) {{ $frontendPool = [string]$fSiteObj.applicationPool }}
    Set-ItemProperty ""IIS:\Sites\$frontendSite"" -Name physicalPath -Value $frontendPath
    Ensure-IisSiteAndPoolRunning $frontendSite $frontendPool
}}

Write-Output 'ROLLBACK_OK'
";
        }

        private static async Task<SshCommand> ExecutePowerShellAsync(SshClient ssh, string script)
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            string commandText = $"powershell -NoProfile -NonInteractive -EncodedCommand {encoded}";

            return await Task.Run(() =>
            {
                var cmd = ssh.CreateCommand(commandText);
                cmd.Execute();
                return cmd;
            });
        }
    }
}
