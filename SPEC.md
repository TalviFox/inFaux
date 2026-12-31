# inFaux Detailed Technical Specification

> **Specification Version:** 1.2.3  
> **Document Status:** Active Specification  
> **Repository:** [TalviFox/inFaux](https://github.com/TalviFox/inFaux)  
> **Companion Document:** [README.md](README.md)

---

## 1. System Architecture & Design Principles

### 1.1 Non-Elevated User-Mode Operation (`asInvoker`)
Traditional Windows hardware monitoring utilities rely on Ring-0 kernel drivers (such as `WinRing0.sys` or custom kernel modules) to interface directly with Model-Specific Registers (MSRs) and Super I/O chipsets. In modern Windows 10 and Windows 11 installations, these drivers frequently violate:
* **Hypervisor-Protected Code Integrity (HVCI) / Memory Integrity**
* **Microsoft Vulnerable Driver Blocklist**
* **Standard User Account Control (UAC) security policies**

`inFaux` operates strictly within the Windows user security context (`asInvoker`). The executable requires **zero elevation**, loads **zero kernel drivers**, installs **zero background services**, and triggers **zero UAC consent dialogs**. If launched with elevated administrative privileges, the application issues a visual notification reminding the user that elevation is neither required nor recommended.

```
+-----------------------------------------------------------------------+
|                             USER SPACE                                |
|                                                                       |
|  +-----------------------------------------------------------------+  |
|  |                            inFaux                               |  |
|  |  +-------------------+  +-------------------+  +-------------+  |  |
|  |  |  Telemetry Engine |  |  Thermo Observer  |  |  Kestrel    |  |  |
|  |  |  (250ms - 1000ms) |  |  (Physics Solver) |  |  REST & WS  |  |  |
|  |  +---------+---------+  +---------+---------+  +------+------+  |  |
|  +------------|----------------------|-------------------|---------+  |
|               |                      |                   |            |
|       Win32 / PDH / COM       SMART NVMe / GPU     Loopback / LAN     |
|               |                      |         (def: 127.0.0.1:8765)  |
+---------------|----------------------|-------------------|------------+
                v                      v                   v
+-----------------------------------------------------------------------+
|                        WINDOWS OS PLATFORM                            |
|  +------------------+  +-------------------+  +--------------------+  |
|  | PDH Perf Counters|  | DXGI / NVML / ADL |  | Windows BLE Stack  |  |
|  | (CPU, RAM, Net)  |  | (DirectX, GPU)    |  | (BTHome v2 Beacons)|  |
|  +------------------+  +-------------------+  +--------------------+  |
+-----------------------------------------------------------------------+
|  ZERO KERNEL DRIVERS  |   ZERO RING-0 HOOKS   |    ZERO BYOVD RISK    |
+-----------------------------------------------------------------------+
```

### 1.2 Memory & Runtime Footprint
* **Runtime:** .NET 10.0 (Windows Desktop runtime, self-contained single-file publish).
* **RAM Footprint:** ~115 MB steady-state private working set.
* **Process Count:** Single process (`inFaux.exe`); zero helper daemons or telemetry collectors.
* **Single Instance Enforcement:** Named system mutex (`inFaux_SingleInstance_Mutex`) ensures one active instance per user session. Subsequent launches focus the active window or flash the system tray icon.
* **Diagnostics & Logging:** Operational logs write to `%LOCALAPPDATA%\inFaux\infaux.log` and unhandled crash dumps always write to `%LOCALAPPDATA%\inFaux\crash.log` regardless of install path or working directory.

---

## 2. The Thermodynamic Observer

Because user-mode processes cannot directly poll the CPU digital thermal sensor (DTS) without kernel privileges, `inFaux` models processor thermodynamics through physical state estimation and ground-truth hardware diode anchoring.

### 2.1 Storage Diode Anchoring (Steady-State Chassis Floor)
Solid-state drives (NVMe and SATA) expose standard hardware diode telemetry through non-elevated Win32 storage IOCTLs (`IOCTL_STORAGE_QUERY_PROPERTY` with `dwDesiredAccess = 0`). Because SSD controller and NAND thermal mass are physically coupled to motherboard copper planes and internal chassis airflow, SSD temperatures provide a stable, load-independent ground-truth anchor ($T_{\text{chassis}}$):

$$T_{\text{ambient}} = \min(T_{\text{NVMe}}, T_{\text{SATA}}) - \Delta T_{\text{offset}}$$

This prevents circular dependencies where CPU load estimations skew the baseline ambient reference.

### 2.2 Direct Liquid Cooler (AIO) Radiator Loop Alignment
When a liquid cooling profile (`AIO`) is active and paired with a radiator exhaust probe (via BTHome v2 Bluetooth telemetry):
* The coolant temperature ($T_{\text{coolant}}$) is anchored directly to measured radiator exhaust airflow.
* Thermal resistance between CPU die, solder thermal interface material (STIM), and the copper cold plate is accounted for:
  $$\theta_{\text{coldplate}} \approx 0.08\,\text{K/W to } 0.14\,\text{K/W}$$
* Under prolonged all-core workloads (e.g. Core i9-14900K, Ryzen 9 7950X), coolant heat soaking is simulated, preventing the cold plate from dissipating heat faster than the physical radiator fluid loop allows.

### 2.3 Copper Integrated Heat Spreader (IHS) Simulation
The thermal mass of the processor package (silicon die, STIM, and nickel-plated copper heat spreader) is solved using an asymmetric first-order Infinite Impulse Response (IIR) low-pass filter:

$$T_{\text{IHS}}[n] = T_{\text{IHS}}[n-1] + \alpha \cdot \left( T_{\text{target}}[n] - T_{\text{IHS}}[n-1] \right)$$

where the smoothing coefficient $\alpha$ is dynamic based on heating or cooling direction:
* **Rapid Thermal Inrush ($\Delta T > 0$):**
  $$\tau_{\text{rise}} = 1.8\,\text{seconds} \quad \implies \quad \alpha_{\text{rise}} = 1 - e^{-\Delta t / \tau_{\text{rise}}}$$
* **Gradual Radiative Dissipation ($\Delta T < 0$):**
  $$\tau_{\text{fall}} = 3.5\,\text{seconds} \quad \implies \quad \alpha_{\text{fall}} = 1 - e^{-\Delta t / \tau_{\text{fall}}}$$

This accurately replicates physical copper heat conduction: silicon heats up near-instantaneously under surge loads, while the cold plate and fin stack dissipate stored thermal energy gradually.

### 2.4 CMOS Dynamic Joule Power Extrapolation
Package wattage is derived in real-time by combining hardware TDP baselines with per-core clock frequency scaling and utilization:

$$P_{\text{dynamic}} = P_{\text{idle}} + \sum_{i=1}^{N_{\text{cores}}} \left( \frac{f_i}{f_{\text{base}}} \right)^2 \cdot U_i \cdot \frac{\text{TDP}}{N_{\text{cores}}}$$

Where:
* $f_i$ is the instantaneous frequency of core $i$ sampled via Performance Data Helper (PDH) performance counters.
* $U_i \in [0, 1]$ is the utilization percentage of core $i$.
* $\text{TDP}$ is the processor thermal design power (auto-detected or overridden in settings).

### 2.5 Localized Per-Core Temperature Modeling
Individual cores and compute clusters (e.g., AMD Zen CCX / CCD or Intel P-Core / E-Core clusters) exhibit non-uniform temperature gradients during asymmetric workloads. `inFaux` distributes thermal load across the package matrix:
* Cores sustaining boost frequencies ($f_i > f_{\text{base}}$) at high loads receive localized positive thermal deltas (+4°C to +18°C above IHS base).
* Idle cores adjacent to loaded clusters reflect conductive bleed while idle isolated cores remain near the cold plate floor.

### 2.6 Thermodynamic Boundary Clamps
Physical boundary clamps ensure thermal metrics remain within physically possible bounds:
* **Cooling Floor Clamp:** $T_{\text{CPU}} \ge T_{\text{ambient}}$ (the CPU cannot read cooler than the air or liquid cooling it).
* **Radiator Delta Clamp:** For liquid-cooled systems, $T_{\text{die}} \ge T_{\text{radiator\_exhaust}} + \Delta T_{\text{TIM\_minimum}}$.
* **Honest Telemetry Tagging:** Every metric emitted via UI, Tray, and API is tagged:
  * `[Measured]` — Direct diode readings (GPU core, GPU hotspot, NVMe drive, BLE thermometers).
  * `[Estimated]` — Solved thermodynamic observer values (CPU package, individual core temperatures).

---

## 3. Hardware Harvesters & Subsystems

### 3.1 Processor (CPU)
* **Performance Counter Queries:** Utilizes Windows PDH (`PdhOpenQuery`, `PdhAddEnglishCounterW`) against `\Processor Information(0,*)\% Processor Performance` to harvest hardware-level core frequencies without driver intervention.
* **Workload Utilization:** Native Win32 `GetSystemTimes` provides lightweight kernel/user/idle time deltas with sub-millisecond overhead.
* **Topology Detection:** WMI and SMBIOS detect core architecture, physical sockets, hyperthreading/SMT threads, and cache hierarchy.

### 3.2 Graphics (GPU & APU)
* **NVIDIA NVML (`nvml.dll`):** Direct dynamically-loaded interop with the vendor driver library in `System32`. Queries core clocks, memory clocks, board power (W), fan speeds, VRAM allocation, and physical core/hotspot diode temperatures.
* **AMD ADL (`atiadlxx.dll`):** Interop with AMD Display Library for Overdrive clock states, board wattage, and diode temperatures.
* **DirectX DXGI COM Interop (`IDXGIFactory1`, `IDXGIAdapter3`):** Zero-driver hardware enumeration, dedicated VRAM queries, and shared system memory usage.
* **Integrated APU / iGPU Classification:**
  * Adapters without discrete VRAM are tagged `IsDiscrete = false`.
  * Telemetry suppresses discrete-only metrics (hotspot, fan RPM).
  * APU power is modeled as a dynamic load-weighted slice (10% to 55%) of the SoC package power.
* **Hardware Label Sanitization & Aliasing:** Strips driver marketing noise (`(R)`, `(TM)`, `Corporation`) and allows user-defined custom aliases synchronized across UI, API, and Stream Deck.

### 3.3 Storage (NVMe & SATA)
* **Drive Geometry & Capacities:** Queried via Win32 `GetDiskFreeSpaceEx` and `DriveInfo`.
* **Throughput Rates:** Real-time disk read/write throughput (MB/s) tracked via PDH `\PhysicalDisk(*)\Disk Read Bytes/sec` and `Disk Write Bytes/sec`.
* **SMART Telemetry:** Standard non-elevated user-mode IOCTL calls (`IOCTL_STORAGE_QUERY_PROPERTY`) retrieve controller temperature, media type (SSD/HDD), bus type (NVMe/SATA/USB), and drive health status.

### 3.4 System Memory (RAM)
* **Global Allocation:** Polled via Win32 `GlobalMemoryStatusEx` for physical memory load %, used/available GB, and committed virtual memory.
* **Module Hardware Details:** SMBIOS queries extract physical DIMM count, manufacturer, part numbers, channel configuration, and configured frequency (MT/s).
* **Pool Telemetry:** Non-paged pool and paged pool allocations are monitored to catch driver memory leaks.

### 3.5 Network & Power / UPS
* **Network Throughput:** Uses `GetIfTable2` / PDH network counters to calculate real-time download/upload rates (Mbps) and link speed. Automatic adapter switching targets the active interface with the highest traffic volume.
* **Battery & UPS:** Calls Win32 `GetSystemPowerStatus` to track AC line status, battery percentage, and remaining runtime. Automatically detects USB-connected uninterruptible power supplies (UPS) on desktop workstations.

### 3.6 Wireless Bluetooth Environmental Telemetry (BTHome v2)
* **Passive BLE Advertisement Watcher:** Leverages the native Windows Runtime Bluetooth API (`Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher`) to passively listen for unencrypted standard BLE beacon packets.
* **No Pairing Required:** Functions continuously without pairing, PIN codes, USB dongles, or companion software.
* **Supported Devices:**
  * Shelly BLU H&T (native out-of-the-box BTHome v2)
  * ThermoBeacon / Qingping beacons
  * Custom ESP32 / ESPHome / Arduino sensor nodes
  * Xiaomi / Tuya thermometers running open BTHome v2 firmware
* **Natural Airflow Modeling:**
  $$\mathbf{Room} \;\longrightarrow\; \mathbf{Case} \;\longrightarrow\; \mathbf{Exhaust}$$
  Automatically upgrades estimated room or chassis calculations to real physical measured diode data when sensors are detected.

---

## 4. Stream Deck Companion Integration

`inFaux` includes an integrated, zero-configuration Elgato Stream Deck plugin located in `integrations/streamdeck/` and packaged as `com.foxden.infaux.streamDeckPlugin`.

### 4.1 In-App Lifecycle Management
* **1-Click Installation:** Directly extracts and registers the plugin into `%APPDATA%\Elgato\StreamDeck\Plugins\` without requiring manual file copying or marketplace accounts.
* **Automatic Version Sync:** Detects existing installations and provides in-app upgrade and clean uninstallation buttons within the Settings view.
* **Self-Healing Reconnect (`v1.2.2`):** Includes automatic reconnect logic with a stale-connection watchdog and fallback request timeout so tiles recover automatically after an `inFaux` restart.

### 4.2 Dynamic Canvas Rendering
* Keys render at 144x144 pixel resolution via HTML5 Canvas / SVG vector rendering.
* Displays real-time hardware gauges for **CPU**, **GPU**, **RAM**, **Network**, and **BT Sensor** with progress arcs, metric units, and status badges.
* **Theme Modes
