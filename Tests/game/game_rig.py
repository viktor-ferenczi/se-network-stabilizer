#!/usr/bin/env python3
"""Game-level rig of the Network Stabilizer (SE-2653).

A Magnetar dedicated server and one headless Pulsar client join over Direct
Transport on 127.0.0.1, inside a private user and network namespace whose
loopback is shaped with netem. Both plugins are compiled from this working copy
as development folders. See README.md next to this file.

    python3 Tests/game/game_rig.py run [--cases both,server_only,baseline,client_only]
    python3 Tests/game/game_rig.py stop
    python3 Tests/game/game_rig.py serve   # a server for steam_pair.sh
    python3 Tests/game/game_rig.py host    # a friends game for steam_pair.sh LOBBY=1

`run` re-executes itself under `unshare -rn`, prints a PASS/FAIL line per check
and a summary, and exits with the number of failed checks.
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import time
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

HOME = Path.home()
REPO = Path(__file__).resolve().parents[2]
TASK = "se2653-game"


def env_path(name: str, default: Path) -> Path:
    return Path(os.environ.get(name, default)).expanduser()


TESTING = env_path("SE2653_TESTING", HOME / "ws/se/testing")
PARALLEL = TESTING / "parallel-test-work"
STEAM = env_path("SE2653_STEAM", HOME / ".steam/steam/steamapps/common")
BIN64 = STEAM / "SpaceEngineers/Bin64"
DS64 = STEAM / "SpaceEngineersDedicatedServer/DedicatedServer64"
# The sdx bench Pulsar: LinuxCompat, DotNetCompat, Remote and Direct Transport
# from dev folders, its data folder is Interim/
PULSAR_TEMPLATE = env_path("SE2653_PULSAR_TEMPLATE", HOME / ".se-test/se2199-pulsar")
MAGNETAR = env_path("SE2653_MAGNETAR", HOME / ".se-test/se2199-magnetar2415")
# A Magnetar config folder another run left (Sources/ with the hub snapshot and
# GitHub/ with the core plugin builds it pins), to start from without GitHub.
# The newest one whose builds are of this Magnetar version when not given.
MAGNETAR_SEED = os.environ.get("SE2653_MAGNETAR_SEED")
# A plugin hub folder (Plugins/*.xml): load both plugins from GitHub through its
# entries, the way players get them, instead of compiling this working copy
HUB = os.environ.get("SE2653_HUB")
REMOTE_REPO = env_path("SE2653_REMOTE", HOME / "ws/se/se1/plugins/remote")
WORLD_ZIP = REMOTE_REPO / "Worlds/RemoteAPITestEarthPlanet.zip"
TC = "/usr/sbin/tc"
# Steam mode: the client joins over Steam with +connect, so it needs a Steam
# client logged in on this user. Netem would cut the server off Steam, so the
# server runs on another host that shapes the traffic between the two (`serve`
# there, SE2653_REMOTE_SERVER=<ip>:<port> here); see README.md.
STEAM_MODE = os.environ.get("SE2653_STEAM_MODE") == "1"
# Friends game: the lobby the client joins, hosted by `host` on another host
JOIN_LOBBY = os.environ.get("SE2653_JOIN_LOBBY")
REMOTE_SERVER = os.environ.get("SE2653_REMOTE_SERVER") or (
    f"lobby {JOIN_LOBBY}" if JOIN_LOBBY else None
)
HOST_IP = (
    os.environ.get("SE2653_HOST_IP")
    or (
        # Nothing inside the namespace, where it isn't needed
        subprocess.run(
            ["hostname", "-I"], capture_output=True, text=True
        ).stdout.split()
        or ["127.0.0.1"]
    )[0]
)

CLIENT_PLUGIN = "40EC3B84-73DE-4E74-A7B4-A186C816B361"
SERVER_PLUGIN = "9A893501-D60B-43D0-9B2E-725EFA470E16"
NETEM = "delay 40ms 20ms distribution normal loss 5%"
WORLD_NAME = "StabilizerTest"
CLIENT_NAME = "Stabilizer"
LOG_PREFIX = "NetworkStabilizer: "

PULSAR_DIR = HOME / f".se-test/{TASK}-c0"
# Older Pulsar builds keep their data in Legacy/
PULSAR_DATA = PULSAR_DIR / (
    "Legacy" if (PULSAR_TEMPLATE / "Legacy/Sources").exists() else "Interim"
)
APPDATA = HOME / f".se-test/{TASK}-c0-data"
DS_ROOT = HOME / f".se-test/{TASK}-ds0"
DS_CONFIG = DS_ROOT / "magnetar"
DS_DATA = DS_ROOT / "data"
DS_CACHE = DS_CONFIG / "GitHub"
WORLD_TEMPLATE = DS_ROOT / "world-template"
RESULTS = HOME / f".se-test/{TASK}-results"
CLIENT_PID = APPDATA / "client.pid"
SERVER_PID = DS_ROOT / "server.pid"

# What the client's SpaceEngineers.cfg says: no first-run screens, experimental on
CLIENT_CFG = {
    "ExperimentalMode": "True",
    "FirstTimeRun": "False",
    "WelcomeScreenCurrentStatus": "1",
    "GDPRConsent": "False",
    "GDPRConsentSentUpdated": "True",
    "GoodBotHints": "False",
}


def log(message: str) -> None:
    print(f"{time.strftime('%H:%M:%S', time.gmtime())}Z {message}", flush=True)


# --- slot ----------------------------------------------------------------------


def claim_slot() -> int:
    out = subprocess.run(
        [str(PARALLEL / "slot.sh"), "claim", TASK],
        check=True,
        capture_output=True,
        text=True,
    ).stdout
    return int(re.findall(r"\d+", out)[-1])


def release_slot(slot: int) -> None:
    subprocess.run(
        [str(PARALLEL / "slot.sh"), "release", str(slot)], capture_output=True
    )


class Slot:
    def __init__(self, n: int):
        self.n = n
        self.remote_port = 25000 + 10 * n
        # A firewall may open only some ports for the server
        self.server_port = int(os.environ.get("SE2653_SERVER_PORT", 28000 + 10 * n))
        self.steam_port = int(os.environ.get("SE2653_STEAM_PORT", 29000 + 10 * n))
        self.client_id = 76561199500010000 + 10 * n


# --- setup ---------------------------------------------------------------------


def register_source(sources: Path, name: str, folder: Path, file: str) -> None:
    tree = ET.parse(sources)
    root = tree.getroot()
    local = root.find("LocalPluginSources")
    if local is None:
        local = ET.SubElement(root, "LocalPluginSources")
    for plugin in local.findall("LocalPlugin"):
        if plugin.findtext("Name") == name:
            local.remove(plugin)
    # With a hub folder the dev folder stays out: it would win over the hub
    # entry of the same Id
    if not HUB:
        plugin = ET.SubElement(local, "LocalPlugin")
        for tag, value in (
            ("Name", name),
            ("Folder", str(folder)),
            ("File", file),
            ("Enabled", "true"),
        ):
            ET.SubElement(plugin, tag).text = value
    # A pre-warmed hub source is never re-resolved: there is no GitHub in the namespace
    age = root.find("MaxSourceAge")
    if age is None:
        age = ET.SubElement(root, "MaxSourceAge")
    age.text = "8760"
    tree.write(sources, encoding="utf-8", xml_declaration=True)


def register_hub(sources: Path, folder: str) -> None:
    tree = ET.parse(sources)
    root = tree.getroot()
    hubs = root.find("LocalHubSources")
    if hubs is None:
        hubs = ET.SubElement(root, "LocalHubSources")
    for hub in list(hubs):
        hubs.remove(hub)
    hub = ET.SubElement(hubs, "LocalHub")
    for tag, value in (("Name", "se2653"), ("Folder", folder), ("Enabled", "true")):
        ET.SubElement(hub, tag).text = value
    tree.write(sources, encoding="utf-8", xml_declaration=True)


def plugin_profile(
    folders: list[tuple[str, bool]], hub: tuple[str, ...], plugin: str | None
) -> str:
    """Profile with our plugin from the hub folder, if one is set, else from source"""
    if plugin and HUB:
        hub += (plugin,)
    elif plugin:
        folders = folders + [(plugin, False)]
    return profile_xml(folders, hub)


def profile_xml(folders: list[tuple[str, bool]], hub: tuple[str, ...] = ()) -> str:
    entries = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>{str(debug).lower()}</DebugBuild></LocalFolderConfig>"
        for i, debug in folders
    )
    github = "".join(
        f"<GitHubPluginConfig><Id>{i}</Id></GitHubPluginConfig>" for i in hub
    )
    return (
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
        f"<Name>Current</Name><GitHub>{github}</GitHub><DevFolder>{entries}</DevFolder>"
        "<Local /><Mods /></Profile>\n"
    )


def magnetar_seed() -> Path:
    if MAGNETAR_SEED:
        return Path(MAGNETAR_SEED).expanduser()
    version = (MAGNETAR / "VERSION").read_text().strip().lstrip("v")
    found = []
    for pattern in ("*/magnetar", "*-magnetar"):
        for root in (HOME / ".se-test", Path("/var/tmp")):
            for folder in list(root.glob(pattern)) + list(
                root.glob(f"*/runs/*/{pattern}")
            ):
                manifest = folder / "GitHub/LinuxCompat-68cd6e19/manifest.xml"
                hubs = list(folder.glob("Sources/Hubs/*.bin"))
                if folder == DS_CONFIG or not hubs or not manifest.exists():
                    continue
                if f"<PulsarVersion>{version}<" in manifest.read_text():
                    found.append((hubs[0].stat().st_mtime, folder))
    if not found:
        sys.exit(f"No Magnetar {version} config to seed from, set SE2653_MAGNETAR_SEED")
    return max(found)[1]


def setup_client() -> None:
    # Pulsar folder of our own, the way new-pulsar-instance.sh makes one:
    # launchers copied, NuGet and Libraries linked, Interim/ copied
    if not (PULSAR_DIR / "Interim.bin").exists():
        log(f"Creating the Pulsar instance {PULSAR_DIR}")
        PULSAR_DIR.mkdir(parents=True, exist_ok=True)
        for entry in PULSAR_TEMPLATE.iterdir():
            if entry.name in ("NuGet", "Libraries"):
                (PULSAR_DIR / entry.name).symlink_to(entry.resolve())
            elif entry.is_file():
                shutil.copy2(entry, PULSAR_DIR / entry.name)
        shutil.copytree(
            PULSAR_TEMPLATE / PULSAR_DATA.name,
            PULSAR_DATA,
            symlinks=True,
            ignore=shutil.ignore_patterns("Preloader", "*.log"),
        )
    if STEAM_MODE:
        # The template's dev folders may be stale: core plugins from the hub
        tree = ET.parse(PULSAR_DATA / "Sources/sources.xml")
        local = tree.getroot().find("LocalPluginSources")
        if local is not None:
            for plugin in list(local):
                local.remove(plugin)
        tree.write(
            PULSAR_DATA / "Sources/sources.xml", encoding="utf-8", xml_declaration=True
        )
        register_source(
            PULSAR_DATA / "Sources/sources.xml", "remote", REMOTE_REPO, "Remote.xml"
        )
    register_source(
        PULSAR_DATA / "Sources/sources.xml",
        "se-network-stabilizer",
        REPO,
        "NetworkStabilizerClient.xml",
    )


def setup(client: bool = True) -> None:
    for path in (
        *((PULSAR_TEMPLATE / "Interim.bin", BIN64) if client else ()),
        MAGNETAR / "MagnetarInterim.bin",
        DS64,
        WORLD_ZIP,
    ):
        if not path.exists():
            sys.exit(f"Missing {path}")

    if client:
        setup_client()

    # Magnetar config folder: a hub snapshot with only our dev folders
    if not (DS_CONFIG / "Sources/Hubs").exists():
        seed = magnetar_seed()
        log(f"Magnetar hub snapshot and plugin builds from {seed}")
        (DS_CONFIG / "Sources").mkdir(parents=True, exist_ok=True)
        shutil.copy2(seed / "Sources/sources.xml", DS_CONFIG / "Sources/sources.xml")
        shutil.copytree(seed / "Sources/Hubs", DS_CONFIG / "Sources/Hubs")
        if (seed / "config.xml").exists():
            shutil.copy2(seed / "config.xml", DS_CONFIG / "config.xml")
        # Copied, so nothing here rewrites a cache another run shares
        shutil.copytree((seed / "GitHub").resolve(), DS_CACHE)
        tree = ET.parse(DS_CONFIG / "Sources/sources.xml")
        local = tree.getroot().find("LocalPluginSources")
        if local is not None:
            for plugin in list(local):
                local.remove(plugin)
        tree.write(
            DS_CONFIG / "Sources/sources.xml", encoding="utf-8", xml_declaration=True
        )
    sources = DS_CONFIG / "Sources/sources.xml"
    register_source(
        sources, "se-network-stabilizer", REPO, "NetworkStabilizerServer.xml"
    )
    if HUB:
        register_hub(sources, HUB)
        register_hub(PULSAR_DATA / "Sources/sources.xml", HUB)

    world_template()


def world_template() -> None:
    """The test world, hosted online"""
    if not (WORLD_TEMPLATE / WORLD_NAME).exists():
        WORLD_TEMPLATE.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(WORLD_ZIP) as archive:
            archive.extractall(WORLD_TEMPLATE)
        (WORLD_TEMPLATE / "RemoteAPITestEarthPlanet").rename(
            WORLD_TEMPLATE / WORLD_NAME
        )
        for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
            path = WORLD_TEMPLATE / WORLD_NAME / name
            text = path.read_text(encoding="utf-8")
            text = re.sub(
                r"<OnlineMode>\w+</OnlineMode>", "<OnlineMode>PUBLIC</OnlineMode>", text
            )
            text = text.replace(
                "<TrashRemovalEnabled>true", "<TrashRemovalEnabled>false"
            )
            path.write_text(text, encoding="utf-8")


# --- processes -----------------------------------------------------------------


def group_members(pgid: int, marker: str) -> list[int]:
    """Processes of this process group whose command line has the marker"""
    pids = []
    for proc in Path("/proc").iterdir():
        if not proc.name.isdigit():
            continue
        try:
            stat = (proc / "stat").read_text()
            fields = stat[stat.rindex(")") + 2 :].split()
            if int(fields[2]) != pgid:
                continue
            if marker.encode() in (proc / "cmdline").read_bytes():
                pids.append(int(proc.name))
        except (OSError, ValueError):
            continue
    return pids


def stop_group(pid_file: Path, marker: str, first: int, grace: float) -> None:
    """Stops the process group this rig started, and nothing else"""
    try:
        pgid = int(pid_file.read_text())
    except (OSError, ValueError):
        return
    for sig, wait in ((first, grace), (signal.SIGTERM, 30), (signal.SIGKILL, 10)):
        if not group_members(pgid, marker):
            break
        try:
            os.killpg(pgid, sig)
        except ProcessLookupError:
            break
        deadline = time.monotonic() + wait
        while time.monotonic() < deadline and group_members(pgid, marker):
            time.sleep(1)
    pid_file.unlink(missing_ok=True)


def run_test(need_gib: str, argv: list[str]) -> list[str]:
    """Wraps a launch in the shared SE1 test lock and the RAM guard"""
    return [str(PARALLEL / "run-test.sh"), "se1", need_gib, "--", *argv]


# --- server --------------------------------------------------------------------


class Server:
    log_file = DS_DATA / "SpaceEngineersDedicated.log"
    out_file = DS_ROOT / "server.log"

    def __init__(self, slot: Slot):
        self.slot = slot
        self.process: subprocess.Popen | None = None
        self.with_plugin = False

    # Client plugin settings of the next launch, for example {"Jitter": "Off"}
    settings: dict[str, str] = {}

    def prepare(self, with_plugin: bool) -> None:
        self.with_plugin = with_plugin
        shutil.rmtree(DS_DATA, ignore_errors=True)
        (DS_DATA / "Saves").mkdir(parents=True)
        world = DS_DATA / "Saves" / WORLD_NAME
        shutil.copytree(WORLD_TEMPLATE / WORLD_NAME, world)

        # The rest comes from the world's own settings
        settings = {
            "LoadWorld": world,
            "IP": "0.0.0.0" if STEAM_MODE else "127.0.0.1",
            "SteamPort": self.slot.steam_port,
            "ServerPort": self.slot.server_port,
            "Administrators": "",
            "ServerName": "Network Stabilizer Test",
            "WorldName": WORLD_NAME,
            "PauseGameWhenEmpty": "false",
            "AutoRestartEnabled": "false",
            "AutoUpdateEnabled": "false",
            "IgnoreLastSession": "true",
            "RemoteApiEnabled": "false",
            "NetworkType": "steam",
        }
        text = (
            '<?xml version="1.0" encoding="utf-8"?>\n'
            '<MyConfigDedicated xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
            'xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n'
            + "".join(f"  <{k}>{v}</{k}>\n" for k, v in settings.items())
            + "</MyConfigDedicated>\n"
        )
        (DS_DATA / "SpaceEngineers-Dedicated.cfg").write_text(text, encoding="utf-8")
        # The checks read the link lines, which servers don't log by default
        (DS_DATA / "Storage").mkdir()
        (DS_DATA / "Storage/NetworkStabilizer.cfg").write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n'
            "<ServerConfig><LogSessions>true</LogSessions></ServerConfig>\n",
            encoding="utf-8",
        )

        # Direct Transport from the hub: its dev folder needs a NuGet restore,
        # which can't reach nuget.org from the namespace
        (DS_CONFIG / "Profiles").mkdir(exist_ok=True)
        (DS_CONFIG / "Profiles/Current.xml").write_text(
            plugin_profile(
                [],
                () if STEAM_MODE else ("direct-transport",),
                SERVER_PLUGIN if with_plugin else None,
            ),
            encoding="utf-8",
        )

    def start(self, timeout: float = 1200) -> None:
        log(f"Starting the server, plugin {'on' if self.with_plugin else 'off'}")
        out = open(self.out_file, "w")
        argv = [
            str(MAGNETAR / "MagnetarInterim.bin"),
            "-multiInstance",
            "-stableLogs",
            "-noimplicitmod",
            "-consent",
            "deny",
            "-config",
            str(DS_CONFIG),
            "-ds64",
            str(DS64),
            "-path",
            str(DS_DATA),
        ]
        env = {**os.environ, "MAGNETAR_GITHUB_CACHE": str(DS_CACHE)}
        if not STEAM_MODE:
            env["SE_DIRECT_TRANSPORT"] = "1"
        self.process = subprocess.Popen(
            run_test("4", argv),
            cwd=MAGNETAR,
            env=env,
            stdout=out,
            stderr=subprocess.STDOUT,
            stdin=subprocess.DEVNULL,
            start_new_session=True,
        )
        SERVER_PID.write_text(str(self.process.pid))
        deadline = time.monotonic() + timeout
        while "Game ready" not in self.out_file.read_text(errors="replace"):
            if self.process.poll() is not None:
                raise RuntimeError(f"The server exited, see {self.out_file}")
            if time.monotonic() > deadline:
                raise TimeoutError(f"The server did not get ready, see {self.out_file}")
            time.sleep(2)
        log("Server ready")

    def stop(self) -> None:
        stop_group(SERVER_PID, str(DS_CONFIG), signal.SIGTERM, 120)
        self.process = None

    def mark(self) -> int:
        return self.log_file.stat().st_size if self.log_file.exists() else 0

    def text(self, since: int = 0) -> str:
        if not self.log_file.exists():
            return ""
        with open(self.log_file, "rb") as f:
            f.seek(since)
            return f.read().decode(errors="replace")


# --- client --------------------------------------------------------------------


class Remote:
    def __init__(self, port: int):
        self.base = f"http://127.0.0.1:{port}"
        creds = base64.b64encode(b"admin:SpaceEngineers").decode()
        self.headers = {
            "Authorization": f"Basic {creds}",
            "Content-Type": "application/json",
        }

    def call(self, method: str, path: str, body=None, timeout: float = 15):
        data = json.dumps(body).encode() if body is not None else None
        request = urllib.request.Request(
            self.base + path, data=data, method=method, headers=self.headers
        )
        with urllib.request.urlopen(request, timeout=timeout) as response:
            outer = json.load(response)
        if not outer.get("Success", outer.get("success", True)):
            raise RuntimeError(str(outer)[:300])
        return outer.get("Data") if "Data" in outer else outer.get("data")

    def get(self, path: str):
        return self.call("GET", path)

    def click(self, text: str, screen: int):
        return self.call(
            "POST", "/v1/input/control/click", {"text": text, "screen": screen}
        )


class Client:
    log_file = APPDATA / "SpaceEngineers.log"
    out_file = APPDATA / "launch.log"

    def __init__(self, slot: Slot):
        self.slot = slot
        self.api = Remote(slot.remote_port)
        self.process: subprocess.Popen | None = None

    # Client plugin settings of the next launch, for example {"Jitter": "Off"}
    settings: dict[str, str] = {}

    # Hosts a friends game instead of joining one (`host`)
    hosting = False

    def prepare(self, with_plugin: bool) -> None:
        folders = [("remote", True)]
        if not STEAM_MODE:
            folders.append(("direct-transport", True))
        (PULSAR_DATA / "Profiles/Current.xml").write_text(
            plugin_profile(folders, (), CLIENT_PLUGIN if with_plugin else None),
            encoding="utf-8",
        )
        APPDATA.mkdir(parents=True, exist_ok=True)
        # The link with probes but no jitter buffer, parity or copies, to see the
        # transport's reliable delivery without the plugin's extra traffic
        config = APPDATA / "Storage/NetworkStabilizer.cfg"
        config.unlink(missing_ok=True)
        settings = dict(self.settings)
        if os.environ.get("SE2653_FEATURES_OFF") == "1":
            settings.update(Jitter="Off", Fec="Off", Duplicate="Off")
        if settings:
            config.parent.mkdir(parents=True, exist_ok=True)
            config.write_text(
                '<?xml version="1.0" encoding="utf-8"?>\n<Config>'
                + "".join(f"<{k}>{v}</{k}>" for k, v in settings.items())
                + "</Config>\n"
            )
        (APPDATA / "Remote.cfg").write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n'
            '<PluginConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
            'xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n'
            "  <Enabled>true</Enabled>\n  <ListenIP>127.0.0.1</ListenIP>\n"
            f"  <ListenPort>{self.slot.remote_port}</ListenPort>\n"
            "  <AdminPassword>SpaceEngineers</AdminPassword>\n</PluginConfig>\n",
            encoding="utf-8",
        )
        items = "".join(
            f'<item><Key>{k}</Key><Value><Value xsi:type="xsd:string">{v}</Value></Value></item>'
            for k, v in CLIENT_CFG.items()
        )
        (APPDATA / "SpaceEngineers.cfg").write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n'
            '<MyObjectBuilder_ConfigData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
            'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
            f"<Data><dictionary>{items}</dictionary></Data></MyObjectBuilder_ConfigData>\n",
            encoding="utf-8",
        )
        self.log_file.unlink(missing_ok=True)

    def start(self, timeout: float = 1200) -> None:
        log("Starting the client")
        argv = [
            str(PULSAR_DIR / "Interim.bin"),
            "-noSplash",
            "-noPrompt",
            "-noUpdate",
            "-multiInstance",
            "-stableLogs",
            "-sources",
            "-bin64",
            str(BIN64),
            "-appdata",
            str(APPDATA),
            "--headless",
            "--no-render",
            "--no-audio",
            "--quality",
            "minimal",
            "--resolution",
            "640x480",
        ]
        if STEAM_MODE:
            if JOIN_LOBBY:
                argv += ["+connect_lobby", JOIN_LOBBY]
            elif not self.hosting:
                argv += [
                    "+connect",
                    REMOTE_SERVER or f"{HOST_IP}:{self.slot.server_port}",
                ]
        else:
            argv[1:1] = ["-lazySteam"]
            argv += [
                "--no-steam",
                "--client-id",
                str(self.slot.client_id),
                "--client-name",
                CLIENT_NAME,
                "--connect",
                f"127.0.0.1:{self.slot.server_port}",
            ]
        command = run_test("3.7", argv)
        if self.hosting:
            # The host is a Steam client on a machine where people play too
            command = [
                str(PARALLEL / "steam-slot.sh"),
                "se1",
                str(APPDATA),
                "--",
                *command,
            ]
        self.process = subprocess.Popen(
            command,
            cwd=PULSAR_DIR,
            env={**os.environ, "PULSAR_NO_RENDER": "true"},
            stdout=open(self.out_file, "w"),
            stderr=subprocess.STDOUT,
            stdin=subprocess.DEVNULL,
            start_new_session=True,
        )
        CLIENT_PID.write_text(str(self.process.pid))
        if not self.hosting:
            self.wait_joined(timeout)

    def alive(self) -> bool:
        return self.process is not None and self.process.poll() is None

    def health(self) -> dict | None:
        try:
            return self.api.get("/v1/perf/health")
        except Exception:  # noqa: BLE001 -- not up yet, or loading
            return None

    def character(self) -> bool:
        try:
            return self.api.get("/v1/character").get("state") not in (None, "dead")
        except Exception:  # noqa: BLE001 -- 503 without a character
            return False

    def wait_joined(self, timeout: float) -> None:
        """Joined a server, with a live character: clicks message boxes away and
        respawns at the first spawn point (the Earth base's medical room)"""
        deadline = time.monotonic() + timeout
        said = False
        while time.monotonic() < deadline:
            if not self.alive():
                raise RuntimeError(f"The client exited, see {self.out_file}")
            health = self.health()
            if health and health.get("sessionActive") and health.get("multiplayer"):
                if not said:
                    log("Client joined the server, spawning")
                    said = True
                if self.character():
                    log("Client has a live character")
                    return
                self.click_through()
            time.sleep(3)
        raise TimeoutError("The client did not join with a live character")

    def click_through(self) -> None:
        try:
            screens = self.api.get("/v1/ui/screens")
        except Exception:  # noqa: BLE001
            return
        for i, screen in enumerate(screens):
            kind = screen.get("type", "")
            buttons = ("OK",) if kind == "MyGuiScreenMessageBox" else ()
            if "Medical" in kind:
                buttons = ("Join", "Respawn")
            for button in buttons:
                try:
                    self.api.click(button, i)
                    break
                except Exception:  # noqa: BLE001 -- the other page of the screen
                    continue

    def hold(self, seconds: float, samples: list) -> tuple[int, int, int]:
        """Stays in the game for this long, sampling the client's health.
        Returns (samples, samples joined with a live character, API failures)."""
        log(f"Holding for {seconds:.0f} s")
        good = failures = total = 0
        joins = None
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            time.sleep(5)
            total += 1
            if not self.alive():
                break
            health = self.health()
            if health is None:
                failures += 1
                continue
            samples.append(health)
            joins = health.get("multiplayerJoins") if joins is None else joins
            if (
                health.get("sessionActive")
                and health.get("multiplayer")
                and health.get("multiplayerJoins") == joins
                and self.character()
            ):
                good += 1
        return total, good, failures

    def stop(self) -> None:
        # Remote's exit runs the game's own exit, where Direct Transport sends its
        # Disconnect; SIGINT and the rest are for a client that doesn't answer
        if self.alive():
            try:
                self.api.call("POST", "/v1/game/exit", {"force": True})
                self.process.wait(60)
            except Exception:  # noqa: BLE001 -- hung or already gone
                pass
        stop_group(CLIENT_PID, str(APPDATA), signal.SIGINT, 60)
        self.process = None

    def text(self) -> str:
        return (
            self.log_file.read_text(errors="replace") if self.log_file.exists() else ""
        )


# --- checks --------------------------------------------------------------------

ERROR = re.compile(
    rf"{LOG_PREFIX}.*(exception|failed|critical|\berror\b(?! correction))"
    r"|at (Shared\.Network\.|Shared\.Stabilizer\.|ClientPlugin\.ClientLink|ClientPlugin\.ProfileStore)",
    re.I,
)


def errors(text: str) -> list[str]:
    return [line.strip() for line in text.splitlines() if ERROR.search(line)]


def link_lines(text: str) -> list[dict]:
    """The client's periodic `Link:` statistics, as numbers"""
    result = []
    for line in text.splitlines():
        if f"{LOG_PREFIX}Link: down:" not in line:
            continue
        down, _, up = line.partition("; up:")
        values = {k: int(v) for k, v in re.findall(r"([a-z]+) (\d+)(?=,|$|;)", down)}
        values |= {
            f"up_{k}": int(v) for k, v in re.findall(r"(sent|parity|copies) (\d+)", up)
        }
        loss = re.search(r"loss ([\d.]+)%", down)
        values["loss"] = float(loss.group(1)) if loss else None
        p99 = re.search(r"p99 (\d+) ms", down)
        values["p99"] = int(p99.group(1)) if p99 else None
        up_loss = re.search(r"loss ([\d.]+)%", up)
        values["up_loss"] = float(up_loss.group(1)) if up_loss else None
        values["line"] = line.split(LOG_PREFIX, 1)[1]
        result.append(values)
    return result


def hook_line(text: str) -> bool:
    return (
        re.search(rf"{LOG_PREFIX}Stabilizing the .* peer-to-peer transport", text)
        is not None
    )


class Report:
    def __init__(self):
        self.rows: list[tuple[str, str, bool, str]] = []
        self.metrics: dict[str, dict] = {}
        self.probes: list[tuple[str, str, str]] = []

    def check(self, case: str, name: str, ok: bool, evidence: str = "") -> bool:
        self.rows.append((case, name, bool(ok), evidence))
        log(
            f"{'PASS' if ok else 'FAIL'} {case}: {name}{' -- ' + evidence if evidence else ''}"
        )
        return ok

    def failures(self) -> int:
        return sum(1 for row in self.rows if not row[2])


def health_summary(samples: list[dict]) -> dict:
    if len(samples) < 2:
        return {}
    pings = [s["pingMs"] for s in samples if s.get("pingMs") is not None]
    ages = sorted(
        s["stateSyncAgeS"] for s in samples if s.get("stateSyncAgeS") is not None
    )
    first, last = samples[0], samples[-1]
    seconds = (last.get("monoS") or 0) - (first.get("monoS") or 0)
    packets = (last.get("stateSyncPackets") or 0) - (first.get("stateSyncPackets") or 0)
    return {
        "samples": len(samples),
        "ping_ms": round(sum(pings) / len(pings), 1) if pings else None,
        "ping_max_ms": round(max(pings), 1) if pings else None,
        "sync_per_s": round(packets / seconds, 1) if seconds > 0 else None,
        "sync_age_p95_s": round(ages[int(0.95 * (len(ages) - 1))], 3) if ages else None,
        "sync_age_max_s": round(ages[-1], 3) if ages else None,
        "pos_jumps": (last.get("posStepJumps") or 0) - (first.get("posStepJumps") or 0),
        "server_sim": round(
            sum(s.get("serverSimRatio") or 0 for s in samples) / len(samples), 2
        ),
    }


# --- the rig -------------------------------------------------------------------


class Rig:
    def __init__(self, args, slot: Slot):
        self.args = args
        self.server = Server(slot)
        self.client = Client(slot)
        self.report = Report()
        self.out = RESULTS / time.strftime("%Y%m%dT%H%M%SZ", time.gmtime())
        self.out.mkdir(parents=True)
        self.server_plugin: bool | None = None
        self.launches = 0

    def shape(self, spec: str | None) -> None:
        if REMOTE_SERVER:
            return  # the server's host shapes the traffic
        if self.args.no_netns:
            if spec:
                raise RuntimeError("netem needs the network namespace")
            return
        subprocess.run([TC, "qdisc", "del", "dev", "lo", "root"], capture_output=True)
        if not spec:
            log("netem off")
            return
        if self.args.shape == "all":
            commands = [
                [
                    "qdisc",
                    "add",
                    "dev",
                    "lo",
                    "root",
                    "netem",
                    "limit",
                    "100000",
                    *spec.split(),
                ]
            ]
        else:
            # Only UDP, the game traffic: the Remote API (TCP) stays unshaped
            commands = [
                ["qdisc", "add", "dev", "lo", "root", "handle", "1:", "prio"],
                [
                    "qdisc",
                    "add",
                    "dev",
                    "lo",
                    "parent",
                    "1:3",
                    "handle",
                    "30:",
                    "netem",
                    "limit",
                    "100000",
                    *spec.split(),
                ],
                [
                    "filter",
                    "add",
                    "dev",
                    "lo",
                    "parent",
                    "1:",
                    "protocol",
                    "ip",
                    "prio",
                    "1",
                    "u32",
                    "match",
                    "ip",
                    "protocol",
                    "17",
                    "0xff",
                    "flowid",
                    "1:3",
                ],
            ]
        for command in commands:
            subprocess.run([TC, *command], check=True)
        log(f"netem on ({self.args.shape}): {spec}")

    def ensure_server(self, with_plugin: bool) -> None:
        if REMOTE_SERVER:
            return
        if (
            self.server_plugin == with_plugin
            and self.server.process
            and self.server.process.poll() is None
        ):
            return
        self.stop_server()
        self.server.prepare(with_plugin)
        self.server.start()
        self.server_plugin = with_plugin

    def stop_server(self) -> None:
        if self.server_plugin is None:
            return
        self.server.stop()
        label = f"server-{'plugin' if self.server_plugin else 'plain'}-{self.launches}"
        for source, name in (
            (self.server.log_file, "ds.log"),
            (self.server.out_file, "stdout.log"),
        ):
            if source.exists():
                shutil.copy2(source, self.out / f"{label}-{name}")
        self.server_plugin = None

    def launch_client(self, with_plugin: bool, timeout: float = 1200) -> None:
        self.launches += 1
        self.client.prepare(with_plugin)
        self.client.start(timeout)

    def wait_left(self, mark: int, timeout: float = 60) -> None:
        """Until the server has let the player go, so the next join is a new one"""
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if "User left" in self.server.text(mark):
                return
            time.sleep(2)
        log("The server did not log the player leaving")

    def stop_client(self, label: str) -> str:
        left = self.server.mark()
        self.client.stop()
        if self.server_plugin is not None:
            self.wait_left(left)
        text = self.client.text()
        (self.out / f"{label}-client.log").write_text(text)
        info = PULSAR_DATA / "info.log"
        if info.exists():
            shutil.copy2(info, self.out / f"{label}-pulsar.log")
        return text

    def save_samples(self, label: str, samples: list) -> None:
        with open(self.out / f"{label}-health.jsonl", "w") as f:
            for s in samples:
                f.write(json.dumps(s) + "\n")
        self.report.metrics[label] = health_summary(samples)

    def held(self, case: str, seconds: float, samples: list) -> None:
        total, good, failures = self.client.hold(seconds, samples)
        self.report.check(
            case,
            f"client stays joined with a live character for {seconds:.0f} s",
            self.client.alive() and good >= total - 3 and total > 0,
            f"{good}/{total} samples joined, {failures} API failures",
        )

    # Case 1
    def both(self) -> None:
        case = "both"
        self.shape(self.args.netem)
        self.ensure_server(True)
        shutil.rmtree(
            APPDATA / "Storage/NetworkStabilizer/Profiles", ignore_errors=True
        )
        mark = self.server.mark()
        self.launch_client(True)
        samples: list = []
        self.held(case, self.args.hold_both, samples)
        self.save_samples(case, samples)
        client = self.stop_client(f"{case}-1")
        server = self.server.text(mark)
        r = self.report
        r.check(
            case,
            "client plugin loaded and hooked the transport",
            hook_line(client),
            grep(client, "peer-to-peer transport"),
        )
        r.check(
            case,
            "server plugin hooked the transport",
            hook_line(self.server.text()),
            grep(self.server.text(), "peer-to-peer transport"),
        )
        r.check(
            case,
            "client: New server",
            "New server " in client,
            grep(client, "New server"),
        )
        r.check(
            case,
            "client: Offering a stabilized link",
            "Offering a stabilized link" in client,
            grep(client, "Offering a stabilized link"),
        )
        r.check(
            case,
            "client: link stabilized",
            "link stabilized" in client,
            grep(client, "link stabilized"),
        )
        r.check(
            case,
            "server: Stabilizing the link of",
            "Stabilizing the link of" in server,
            grep(server, "Stabilizing the link of"),
        )
        links = link_lines(client)
        last = links[-1] if links else {}
        r.check(
            case,
            "client Link: lines show delivered > 0 and rebuilt > 0",
            last.get("delivered", 0) > 0 and last.get("rebuilt", 0) > 0,
            f"{len(links)} lines, last: {last.get('line', 'none')}",
        )
        profiles = sorted(
            (APPDATA / "Storage/NetworkStabilizer/Profiles").glob("*.xml")
        )
        r.check(
            case,
            "profile XML written",
            bool(profiles),
            ", ".join(p.name for p in profiles),
        )
        r.check(
            case,
            "server: Link of <id> closed on disconnect",
            "closed. From the client" in server,
            grep(server, "closed. From the client"),
        )

        # Reconnect to the same server
        mark = self.server.mark()
        self.launch_client(True, timeout=600)
        deadline = time.monotonic() + 120
        while (
            time.monotonic() < deadline and "link stabilized" not in self.client.text()
        ):
            time.sleep(5)
        time.sleep(35)  # one Link: line
        client2 = self.stop_client(f"{case}-2")
        r.check(
            case,
            "reconnect: Known server",
            "Known server " in client2,
            grep(client2, "Known server"),
        )
        r.check(
            case,
            "reconnect: link stabilized again",
            "link stabilized" in client2,
            grep(client2, "link stabilized"),
        )
        server = self.server.text(mark)
        for label, text in (
            ("client", client + client2),
            ("server", self.server.text()),
        ):
            found = errors(text)
            r.check(
                case,
                f"no NetworkStabilizer errors in the {label} log",
                not found,
                " | ".join(found[:3]),
            )

    # Case 2
    def client_only(self) -> None:
        case = "client_only"
        self.shape(self.args.netem)
        self.ensure_server(False)
        mark = self.server.mark()
        self.launch_client(True)
        samples: list = []
        self.held(case, self.args.hold, samples)
        self.save_samples(case, samples)
        client = self.stop_client(case)
        server = self.server.text(mark)
        r = self.report
        r.check(
            case,
            "client: Offering a stabilized link",
            "Offering a stabilized link" in client,
            grep(client, "Offering a stabilized link"),
        )
        r.check(
            case,
            "client: never link stabilized",
            "link stabilized" not in client,
            grep(client, "link stabilized"),
        )
        r.check(
            case,
            "server without the plugin logs nothing of it",
            LOG_PREFIX not in self.server.text(),
            grep(self.server.text(), LOG_PREFIX),
        )
        found = errors(client)
        r.check(
            case,
            "no NetworkStabilizer errors in the client log",
            not found,
            " | ".join(found[:3]),
        )
        log(f"Server lines about the Hello: {grep(server, 'tamper') or 'none'}")

    # Case 3
    def server_only(self) -> None:
        case = "server_only"
        self.shape(self.args.netem)
        self.ensure_server(True)
        mark = self.server.mark()
        self.launch_client(False)
        samples: list = []
        self.held(case, self.args.hold, samples)
        self.save_samples(case, samples)
        client = self.stop_client(case)
        time.sleep(5)
        server = self.server.text(mark)
        r = self.report
        r.check(
            case, "server plugin hooked the transport", hook_line(self.server.text())
        )
        r.check(
            case,
            "client without the plugin logs nothing of it",
            LOG_PREFIX not in client,
            grep(client, LOG_PREFIX),
        )
        r.check(
            case,
            "server: never Stabilizing the link of",
            "Stabilizing the link of" not in server,
            grep(server, "Stabilizing the link of"),
        )
        found = errors(server)
        r.check(
            case,
            "no NetworkStabilizer errors in the server log",
            not found,
            " | ".join(found[:3]),
        )

    # Case 4: the same as case 1 without netem, for the health comparison
    def baseline(self) -> None:
        case = "baseline"
        self.shape(None)
        self.ensure_server(True)
        shutil.rmtree(
            APPDATA / "Storage/NetworkStabilizer/Profiles", ignore_errors=True
        )
        self.launch_client(True)
        samples: list = []
        self.held(case, self.args.hold, samples)
        self.save_samples(case, samples)
        client = self.stop_client(case)
        r = self.report
        r.check(
            case,
            "client: link stabilized",
            "link stabilized" in client,
            grep(client, "link stabilized"),
        )
        links = link_lines(client)
        if links:
            log(f"baseline last Link: {links[-1]['line']}")
        found = errors(client)
        r.check(
            case,
            "no NetworkStabilizer errors in the client log",
            not found,
            " | ".join(found[:3]),
        )

    # Case 5, diagnostics: how much later the transport delivers reliable packets
    # than unreliable ones, per netem level. Needs NETWORK_STABILIZER_PROBE_MS.
    def reliable(self) -> None:
        self.ensure_server(True)
        for level in self.args.probe_levels.split("|"):
            case = f"reliable {level or 'no netem'}"
            self.shape(level or None)
            mark = self.server.mark()
            label = f"reliable-{len(self.report.probes)}"
            # The join (world download) is reliable traffic too, under the same netem
            started = time.monotonic()
            try:
                self.launch_client(True, timeout=600)
            except (TimeoutError, RuntimeError) as e:
                self.report.check(case, "client joins", False, str(e))
                self.stop_client(label)
                self.report.probes.append((level or "no netem", f"no join: {e}", ""))
                self.shape(None)
                continue
            joined = time.monotonic() - started
            samples: list = []
            self.held(case, self.args.hold, samples)
            self.save_samples(label, samples)
            client = self.stop_client(label)
            deadline = time.monotonic() + (0 if REMOTE_SERVER else 30)
            while "Probes from " not in self.server.text(mark):
                if time.monotonic() > deadline:
                    break
                time.sleep(2)
            server = self.server.text(mark)
            down = probe_line(client, "Probes from the server: ")
            up = probe_line(server, "Probes from ")
            # A remote server logs its end (up) in its own log
            self.report.check(
                case, "probe results", bool(down and (up or REMOTE_SERVER))
            )
            self.report.probes.append(
                (f"{level or 'no netem'}, joined in {joined:.0f} s", down, up)
            )
            self.shape(None)

    # Case 6: the game's own health with and without the client plugin, per netem
    # level, each join starting from an empty profile. No probes: they would add
    # traffic to one side of the comparison only.
    def matrix(self) -> None:
        self.ensure_server(True)
        for level in self.args.matrix_levels.split("|"):
            for variant in self.args.matrix_variants.split("|"):
                # "off", "on", or "on" with client settings: "on Jitter=Off"
                words = variant.split()
                plugin = words[0] == "on"
                self.client.settings = dict(w.split("=", 1) for w in words[1:])
                case = f"{variant:3} {level or 'no netem'}"
                # A variant listed again is a repeat: keep each one's results
                repeat = sum(1 for key in self.report.metrics if key.startswith(case))
                if repeat:
                    case += f" #{repeat + 1}"
                label = f"matrix-{len(self.report.metrics)}"
                self.shape(level or None)
                shutil.rmtree(
                    APPDATA / "Storage/NetworkStabilizer/Profiles", ignore_errors=True
                )
                started = time.monotonic()
                try:
                    self.launch_client(plugin, timeout=600)
                except (TimeoutError, RuntimeError) as e:
                    self.report.check(case, "client joins", False, str(e))
                    self.stop_client(label)
                    self.report.metrics[case] = {"join_s": None}
                    self.shape(None)
                    continue
                joined = time.monotonic() - started
                samples: list = []
                self.held(case, self.args.hold, samples)
                self.save_samples(label, samples)
                self.report.metrics[case] = {
                    "join_s": round(joined),
                    **self.report.metrics.pop(label),
                }
                client = self.stop_client(label)
                if plugin:
                    links = link_lines(client)
                    if links:
                        log(f"{case} last Link: {links[-1]['line']}")
                    found = errors(client)
                    self.report.check(
                        case,
                        "no NetworkStabilizer errors in the client log",
                        not found,
                        " | ".join(found[:3]),
                    )
                self.shape(None)

    def run(self) -> int:
        cases = {
            "matrix": self.matrix,
            "both": self.both,
            "client_only": self.client_only,
            "server_only": self.server_only,
            "baseline": self.baseline,
            "reliable": self.reliable,
        }
        try:
            for name in self.args.cases.split(","):
                log(f"=== case {name}")
                try:
                    cases[name]()
                except Exception as e:  # noqa: BLE001 -- report and go on
                    self.report.check(
                        name, "case ran to the end", False, f"{type(e).__name__}: {e}"
                    )
                    self.stop_client(f"{name}-aborted")
        finally:
            self.client.stop()
            self.stop_server()
            self.shape(None)
        return self.summary()

    def summary(self) -> int:
        print("\n==== SUMMARY ====")
        for case, name, ok, evidence in self.report.rows:
            print(f"{'PASS' if ok else 'FAIL'}  {case:12} {name}")
        if self.report.metrics:
            print("\nClient health (Remote /v1/perf/health, 5 s samples):")
            keys = [
                "join_s",
                "samples",
                "ping_ms",
                "ping_max_ms",
                "sync_per_s",
                "sync_age_p95_s",
                "sync_age_max_s",
                "pos_jumps",
                "server_sim",
            ]
            width = max(12, *(len(label) for label in self.report.metrics))
            print(f"{'case':{width}} " + " ".join(f"{k:>14}" for k in keys))
            for label, values in self.report.metrics.items():
                print(
                    f"{label:{width}} "
                    + " ".join(f"{str(values.get(k)):>14}" for k in keys)
                )
        if self.report.probes:
            print(
                "\nReliable vs unreliable probes, delay over the fastest unreliable one:"
            )
            for level, down, up in self.report.probes:
                print(f"{level}\n  down: {down}\n  up:   {up}")
        failed = self.report.failures()
        print(
            f"\n{len(self.report.rows) - failed} passed, {failed} failed. Logs: {self.out}"
        )
        (self.out / "summary.json").write_text(
            json.dumps(
                {
                    "rows": self.report.rows,
                    "metrics": self.report.metrics,
                    "probes": self.report.probes,
                },
                indent=1,
            )
        )
        return failed


def probe_line(text: str, needle: str) -> str:
    """The probe summary of the last link closed in the log"""
    lines = [line for line in text.splitlines() if needle in line]
    return lines[-1].split(needle, 1)[1].strip()[:400] if lines else ""


def grep(text: str, needle: str, limit: int = 2) -> str:
    lines = [line.strip() for line in text.splitlines() if needle in line]
    return " | ".join(line[-220:] for line in lines[:limit])


def serve() -> int:
    """Runs only the server, with the plugin, for a client on another host,
    until DS_ROOT/stop appears. Its log keeps the probe results of every link."""
    if "reliable" in os.environ.get("SE2653_SERVE_CASES", "reliable"):
        os.environ.setdefault("NETWORK_STABILIZER_PROBE_MS", "100")
    setup(client=False)
    slot = Slot(claim_slot())
    stop_file = DS_ROOT / "stop"
    stop_file.unlink(missing_ok=True)
    server = Server(slot)
    try:
        server.prepare(True)
        server.start()
        log(f"Serving on {HOST_IP}:{slot.server_port}, touch {stop_file} to stop")
        while not stop_file.exists():
            if server.process.poll() is not None:
                log("The server exited")
                return 1
            time.sleep(2)
    finally:
        server.stop()
        release_slot(slot.n)
        out = RESULTS / time.strftime("%Y%m%dT%H%M%SZ-serve", time.gmtime())
        out.mkdir(parents=True, exist_ok=True)
        if Server.log_file.exists():
            shutil.copy2(Server.log_file, out / "ds.log")
        log(f"Server log: {out / 'ds.log'}")
    return 0


def host() -> int:
    """Hosts the world as a Steam friends game with the client plugin, for a
    client on another host to join (SE2653_JOIN_LOBBY there), until
    APPDATA/stop appears. SE2653_HOST_SETTINGS sets client plugin options, like
    'Host=false HostAllowFec=false'."""
    for path in (PULSAR_TEMPLATE / "Interim.bin", BIN64, WORLD_ZIP):
        if not path.exists():
            sys.exit(f"Missing {path}")
    setup_client()
    world_template()
    slot = Slot(claim_slot())
    stop_file = APPDATA / "stop"
    client = Client(slot)
    client.hosting = True
    client.settings = dict(
        item.split("=", 1)
        for item in os.environ.get("SE2653_HOST_SETTINGS", "").split()
    )
    try:
        client.prepare(True)
        stop_file.unlink(missing_ok=True)
        world = APPDATA / "Saves" / WORLD_NAME
        shutil.rmtree(world, ignore_errors=True)
        shutil.copytree(WORLD_TEMPLATE / WORLD_NAME, world)
        client.start()
        deadline = time.monotonic() + 600
        while True:
            if not client.alive():
                log(f"The host exited, see {client.out_file}")
                return 1
            if time.monotonic() > deadline:
                log("The host did not reach the main menu")
                return 1
            try:
                if any(
                    "MainMenu" in x["type"] for x in client.api.get("/v1/ui/screens")
                ):
                    break
            except Exception:  # noqa: BLE001 -- not up yet
                pass
            time.sleep(3)
        mode = os.environ.get("SE2653_HOST_MODE", "FRIENDS")
        client.api.call(
            "POST", "/v1/game/load", {"path": str(world), "onlineMode": mode}
        )
        # The host needs no character, the lobby is up once the plugin says so
        lobby = []
        deadline = time.monotonic() + 600
        while not lobby:
            if not client.alive() or time.monotonic() > deadline:
                log("The host did not start hosting")
                return 1
            time.sleep(3)
            lobby = re.findall(r"Hosting the game (\d+)", client.text())
        log(f"Hosting lobby {lobby[-1]} ({mode}), touch {stop_file} to stop")
        while not stop_file.exists():
            if not client.alive():
                log("The host exited")
                return 1
            time.sleep(2)
    finally:
        text = client.text() if client.log_file.exists() else ""
        client.stop()
        release_slot(slot.n)
        out = RESULTS / time.strftime("%Y%m%dT%H%M%SZ-host", time.gmtime())
        out.mkdir(parents=True, exist_ok=True)
        (out / "host.log").write_text(text, encoding="utf-8")
        log(f"Host log: {out / 'host.log'}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument("command", choices=("run", "setup", "stop", "serve", "host"))
    parser.add_argument("--cases", default="both,server_only,baseline,client_only")
    parser.add_argument("--netem", default=NETEM)
    parser.add_argument(
        "--shape",
        choices=("udp", "all"),
        default="udp",
        help="shape only UDP (the game traffic) or everything on lo",
    )
    parser.add_argument(
        "--hold", type=float, default=120, help="seconds joined in cases 2 to 4"
    )
    parser.add_argument(
        "--hold-both", type=float, default=180, help="seconds joined in case 1"
    )
    parser.add_argument(
        "--no-netns",
        action="store_true",
        help="run on the host's network, without netem (baseline case only); "
        "lets the loaders download a hub plugin from GitHub",
    )
    parser.add_argument(
        "--probe-levels",
        default="|delay 40ms 10ms loss 5%|delay 40ms 10ms loss 20%|delay 40ms 10ms loss 60%",
        help="netem settings of the reliable case, separated by |, empty for none",
    )
    parser.add_argument(
        "--matrix-levels",
        default="|".join(
            (
                "",
                "delay 40ms 20ms distribution normal",
                "delay 40ms 10ms loss 5%",
                "delay 40ms 10ms loss 20%",
                "delay 40ms loss gemodel 2% 40% 100% 0%",
                "delay 40ms 10ms reorder 25% 50% duplicate 5%",
                "delay 150ms 30ms loss 2%",
            )
        ),
        help="netem settings of the matrix case, separated by |, empty for none",
    )
    parser.add_argument(
        "--matrix-variants",
        default="off|on",
        help="client setups of the matrix case, separated by |: off (no client "
        "plugin), on, or on with settings, like 'on Jitter=Off Reorder=Off'",
    )
    args = parser.parse_args()
    if "reliable" in args.cases.split(","):
        os.environ.setdefault("NETWORK_STABILIZER_PROBE_MS", "100")

    if args.command == "stop":
        stop_group(CLIENT_PID, str(APPDATA), signal.SIGINT, 60)
        stop_group(SERVER_PID, str(DS_CONFIG), signal.SIGTERM, 120)
        return 0
    if args.command == "setup":
        setup()
        return 0
    if args.command == "serve":
        return serve()
    if args.command == "host":
        return host()

    # The run lives in a private user and network namespace: netem on its loopback
    if args.no_netns or STEAM_MODE:
        setup()
    elif os.environ.get("SE2653_NETNS") != "1":
        setup()
        os.execvpe(
            "unshare",
            ["unshare", "-rn", sys.executable, *sys.argv],
            {**os.environ, "SE2653_NETNS": "1"},
        )
    if not (args.no_netns or STEAM_MODE):
        subprocess.run(["ip", "link", "set", "lo", "up"], check=True)
    slot = Slot(claim_slot())
    log(
        f"Slot {slot.n}: Remote {slot.remote_port}, server {slot.server_port}, client id {slot.client_id}"
    )
    try:
        return Rig(args, slot).run()
    finally:
        release_slot(slot.n)


if __name__ == "__main__":
    sys.exit(main())
