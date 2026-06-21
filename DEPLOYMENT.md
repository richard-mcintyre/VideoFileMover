# VideoFileMonitor — Deployment Guide

This guide covers publishing, installing as a Windows Service, and configuring IIS as a reverse proxy so the app is accessible at `http://someserver/monitor`.

---

## Prerequisites

- .NET 10 SDK (build machine) or .NET 10 Runtime (server)
- Windows Server 2016+ or Windows 10/11 (64-bit)
- IIS with the following modules installed on the server:
  - **Application Request Routing (ARR)** — [download](https://www.iis.net/downloads/microsoft/application-request-routing)
  - **URL Rewrite** — [download](https://www.iis.net/downloads/microsoft/url-rewrite)
  - **WebSocket Protocol** — enabled via Windows Features / Server Roles

---

## Step 1 — Publish the Application

Run the following from the repo root (or from the `VideoFileMonitor` project folder):

```powershell
dotnet publish .\VideoFileMonitor\VideoFileMonitor.csproj `
  -c Release `
  -r win-x64 `
  --self-contained false `
  -o C:\deploy\VideoFileMonitor
```

**Options explained:**

| Option | Purpose |
|---|---|
| `-c Release` | Release build (optimised, no debug symbols) |
| `-r win-x64` | Target Windows 64-bit runtime |
| `--self-contained false` | Requires .NET 10 Runtime installed on server (smaller output) |
| `-o` | Output directory — choose a stable path, the SQLite DB is written here |

> If .NET 10 is **not** installed on the server, add `--self-contained true` to bundle the runtime into the output.

---

## Step 2 — Configure `appsettings.json`

Before installing the service, update `C:\deploy\VideoFileMonitor\appsettings.json` for the production environment:

```json
{
  "Kestrel": {
    "Endpoints": {
      "Http": {
        "Url": "http://localhost:5100"
      }
    }
  },
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "Microsoft.AspNetCore": "Warning"
    }
  },
  "AllowedHosts": "*"
}
```

Kestrel binds to **`http://localhost:5100`** only — it is not exposed externally. IIS handles the public-facing port.

---

## Step 3 — Install as a Windows Service

Open an **elevated** PowerShell prompt on the server.

### 3a — Create the service

```powershell
New-Service `
  -Name "VideoFileMonitor" `
  -BinaryPathName "C:\deploy\VideoFileMonitor\VideoFileMonitor.exe" `
  -DisplayName "Video File Monitor" `
  -Description "Watches source folders and moves video files to destination." `
  -StartupType Automatic
```

### 3b — Set the service account (recommended)

By default the service runs as `LocalSystem`, which has broad access. If the source/destination folders are on a network share or require a specific user, configure a dedicated service account:

```powershell
$cred = Get-Credential   # enter DOMAIN\ServiceAccount and password
$svc = Get-WmiObject Win32_Service -Filter "Name='VideoFileMonitor'"
$svc.Change($null, $null, $null, $null, $null, $null, $cred.UserName, $cred.GetNetworkCredential().Password)
```

Ensure the service account has:
- **Read/Write** on the configured source folders
- **Read/Write** on the configured destination folders
- **Read/Write** on `C:\deploy\VideoFileMonitor\` (for the SQLite database)

### 3c — Start the service

```powershell
Start-Service VideoFileMonitor
Get-Service VideoFileMonitor   # should show Status: Running
```

### 3d — View logs

The app writes structured logs to the Windows Event Log as source `VideoFileMonitor`. View them with:

```powershell
Get-EventLog -LogName Application -Source VideoFileMonitor -Newest 50
```

---

## Step 4 — Configure IIS

### 4a — Enable required features

**Windows 10/11:**

1. Open **Control Panel → Programs → Turn Windows features on or off**
2. Expand **Internet Information Services → World Wide Web Services → Application Development Features**
3. Check **WebSocket Protocol**
4. Also ensure **Internet Information Services → Web Management Tools → IIS Management Console** is checked
5. Click **OK** and wait for the install to complete

**Windows Server:**

In **Server Manager → Manage → Add Roles and Features**:

- Web Server (IIS) → Web Server → Application Development → **WebSocket Protocol**

---

After IIS is installed, install **ARR** and **URL Rewrite** using the downloaded installers from the prerequisites section above. ARR installs URL Rewrite as a dependency; install ARR first.

### 4b — Enable proxy mode in ARR

Open **IIS Manager**, click the server node, open **Application Request Routing Cache**, then click **Server Proxy Settings** in the Actions pane and check **Enable proxy**. Click **Apply**.

### 4c — Set Application Pool to No Managed Code

Since IIS is acting as a **pure reverse proxy** (not hosting a .NET app directly), the application pool must be set to **No Managed Code**. Without this, IIS's managed pipeline intercepts WebSocket upgrades and breaks the Blazor Server circuit connection.

1. In IIS Manager click **Application Pools**
2. Find the pool used by **Default Web Site** (typically `DefaultAppPool`)
3. Right-click → **Basic Settings**
4. Set **.NET CLR Version** to **No Managed Code**
5. Click **OK**, then right-click the pool → **Recycle**

### 4e — Create the IIS Application

1. In IIS Manager expand **Sites → Default Web Site** (or whichever site handles port 80/443).
2. Right-click → **Add Application**
   - **Alias:** `monitor`
   - **Physical path:** `C:\deploy\VideoFileMonitor` (the publish output folder)
   - **Application Pool:** any pool (the app doesn't use IIS worker process directly — it just needs the `web.config` to be served)
3. Click **OK**.

> The physical path must exist and contain the `web.config` file that was published with the app.

### 4f — Verify `web.config`

The published `web.config` at `C:\deploy\VideoFileMonitor\web.config` should contain:

```xml
<?xml version="1.0" encoding="UTF-8"?>
<configuration>
  <system.webServer>
    <rewrite>
      <rules>
        <rule name="VideoFileMonitor Proxy" stopProcessing="true">
          <match url="^(.*)$" />
          <action type="Rewrite" url="http://localhost:5100/monitor/{R:1}" />
        </rule>
      </rules>
    </rewrite>

    <security>
      <requestFiltering>
        <requestLimits maxAllowedContentLength="104857600" />
      </requestFiltering>
    </security>
  </system.webServer>
</configuration>
```

This rule rewrites all requests under `/monitor` to `http://localhost:5100/monitor`, which is where Kestrel is listening.

---

## Step 5 — Configure WebSocket Forwarding (SignalR)

Blazor Server uses SignalR over WebSockets. The published `web.config` includes `<webSocket enabled="false" />`, which is **required** for ARR reverse proxy setups.

**Why `enabled="false"`?** When IIS's WebSocket Protocol feature is installed, IIS tries to handle WebSocket upgrades natively before ARR can proxy them. This causes the connection to be closed immediately (status 1006), breaking the Blazor circuit. Setting `enabled="false"` disables IIS's native WebSocket handler so that ARR forwards the `/_blazor` WebSocket connection through to Kestrel correctly.

### 5a — Unlock the `webSocket` configuration section

By default, IIS locks the `system.webServer/webSocket` section so it cannot be configured per-application in a `web.config`. You must unlock it once on the server before the app will start correctly. Open an **elevated** command prompt and run:

```cmd
%windir%\system32\inetsrv\appcmd.exe unlock config -section:system.webServer/webSocket
```

This is a **one-time, server-wide** change. Without it, navigating to the app returns HTTP 500.19 (error code 0x80070021) with the `WebSocketModule` listed as the offending module.

WebSocket support works correctly once:
1. The **WebSocket Protocol** Windows feature was installed in Step 4a
2. The `webSocket` section has been unlocked with the `appcmd` command above
3. The `web.config` contains `<webSocket enabled="false" />` (already included in the published config)

---

## Step 6 — Windows Firewall

The Kestrel port (`5100`) should **not** be opened in the firewall — it only needs to be reachable from IIS on the same machine (`localhost`). There is nothing to configure here unless IIS and Kestrel are on separate machines.

Ensure port **80** (and **443** if using HTTPS) is open for inbound connections to IIS.

---

## Accessing the Application

Browse to:

```
http://your-server-name/monitor
```

---

## Updating the Application

1. Stop the service:
   ```powershell
   Stop-Service VideoFileMonitor
   ```
2. Publish the new build to the same output folder (files are overwritten; the `monitor.db` database is preserved):
   ```powershell
   dotnet publish .\VideoFileMonitor\VideoFileMonitor.csproj `
     -c Release -r win-x64 --self-contained false `
     -o C:\deploy\VideoFileMonitor
   ```
3. Start the service:
   ```powershell
   Start-Service VideoFileMonitor
   ```

---

## Uninstalling the Service

```powershell
Stop-Service VideoFileMonitor
Remove-Service VideoFileMonitor   # PowerShell 6+ / .NET 5+
# or on older PowerShell:
sc.exe delete VideoFileMonitor
```

---

## Troubleshooting

| Symptom | Likely cause | Fix |
|---|---|---|
| `502 Bad Gateway` | Kestrel not running or wrong port | Check service is running; verify `appsettings.json` Kestrel URL is `http://localhost:5100` |
| `404` on `/monitor` | IIS application not created or URL Rewrite not installed | Verify IIS app alias is `monitor`; confirm URL Rewrite module is installed |
| `500.19` / error 0x80070021 / WebSocketModule | `webSocket` section locked in IIS | Run `%windir%\system32\inetsrv\appcmd.exe unlock config -section:system.webServer/webSocket` in an elevated prompt |
| SignalR disconnects / Blazor reconnect loop | IIS WebSocket module conflicting with ARR | Ensure `<webSocket enabled="false" />` is in `web.config`; IIS's native WebSocket handler must not intercept the upgrade |
| `Access Denied` on source/destination folders | Service account lacks permissions | Grant the service account read/write on the relevant folders |
| DB migration errors on startup | Permissions on deploy folder | Ensure service account has write access to `C:\deploy\VideoFileMonitor\` |
| `503 Service Unavailable` | App pool stopped | Check IIS app pool associated with Default Web Site is running |
