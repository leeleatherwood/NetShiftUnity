# NetShift for Unity

![Unity](https://img.shields.io/badge/Unity-6+-black?style=flat-square&logo=unity)
![License](https://img.shields.io/badge/License-MPL_2.0-blue.svg?style=flat-square)
![Status](https://img.shields.io/badge/Status-Alpha-orange?style=flat-square)

> **Development State: Alpha**  
> NetShift is currently under heavy development. The core architecture is functional, but it is **not yet production ready**. APIs are subject to change, and edge cases are still being ironed out. However, active testing, bug reports, and feedback are highly welcomed as the framework matures!

This repository is the **Unity binding** of NetShift. The netcode engine itself is `netshift_core.dll`, shipped here as a binary and developed separately — a port to another engine is a new binding against an unchanged core, which is why this repo is named for the engine it targets rather than for the whole project.

NetShift is a custom, highly optimized, server-authoritative multiplayer netcode framework designed for Unity. Built from the ground up to integrate deeply with Unity's Data-Oriented Technology Stack (DOTS)—specifically utilizing `Unity.Collections`, `Unity.Jobs`, and the Burst compiler—NetShift is engineered to support fast-paced, competitive gameplay where precision and responsiveness are paramount.

Architecturally, NetShift adopts a deterministic, tick-based simulation model similar to the networking principles popularized by the Source engine. By strictly decoupling the network simulation tick rate from the client's rendering frame rate, the framework ensures consistent state calculation across all peers. 

## Quick Setup

Because the NetShift ecosystem relies on custom C# Source Generators and specific DOTS package versions, the framework is currently distributed as a full Unity project. 

> ⚠️ **Note on Standalone Packages:** While it is technically possible to manually extract the NetShift modules into an existing project today, the codebase is not yet mature or validated enough to support that workflow out-of-the-box. Official standalone releases (e.g., via GitHub Releases) are planned for the future once the core architecture fully stabilizes.

1. **Clone the Repository:** 
   ```bash
   git clone https://github.com/NetShift/NetShiftUnity.git
   ```
2. **Open in Unity:** Open the cloned repository folder via Unity Hub using Unity **6000.3.19f1** (Unity 6) or newer.
3. **Explore the Demo:** Navigate to `Assets/BATTLEOVERRIDE/NetShiftDemo/Scenes` for the CharacterController-based multiplayer demo, or `Assets/BATTLEOVERRIDE/NetShift/Samples/QuickStart` for the 77-line prediction sample.
4. **Explore the Benchmarks:** Navigate to `Assets/BATTLEOVERRIDE/NetShiftBenchmarks/Benchmarks` to test raw framework performance (e.g., the Bouncing Cubes stress test).

> **Connecting a client:** the native transport runs netcode.io in Secure mode, so a client needs a **ConnectToken** issued against the server's private key — set `RustNativeTransport.ConnectToken` before calling `ConnectClient()`. `StartHost` self-issues one for local play; a real deployment gets tokens from a login/matchmaker service via `netshift_generate_connect_token`.

### Developer scripts

| Script | Purpose |
|---|---|
| `build_netshift_core.ps1` | Builds the Rust core in release and deploys the DLL/PDB to `Assets/Plugins`. |
| `build_source_generators.ps1` | Builds the Roslyn analyzer in release and copies it into the package. |
| `verify_compile.sh` | Compiles every assembly with Unity's own Roslyn without opening the Editor — including the **player** (`#else` `DllImport`) branch, which Unity's recorded response files never cover. |

## Core Philosophy

At the heart of NetShift is a strict architectural separation between the **Player (Session)** and the **Character (Entity)**, underpinned by a rigid distinction between **Ownership** and **Control**:

* **Ownership vs. Control:** In NetShift, the Server acts as the ultimate **Owner** of the game world, maintaining the absolute truth regarding physics, positions, and interactions. A connected Client is treated simply as a **Controller**—a peer granted the temporary privilege to send inputs to a specific entity. If a client predicts an impossible or invalid action, the Server's authoritative simulation will seamlessly override and correct the client's local state.

* **Snapshot / Command Architecture:** The framework is built on a deterministic Snapshot and Command model, mirroring the networking paradigms found in modern competitive engines like Source. This approach ensures that highly dynamic gameplay events are resolved fairly, predictably, and consistently across all connected clients.

## Key Features & Systems

* **Server-Auth Core:** Operates on a strict client-server model where the server holds absolute authority over game state, inherently preventing malicious clients from injecting invalid physics or coordinates.

* **State-Based Design (Snapshot & Delta Replication):** Uses continuous world state snapshots paired with highly compressed delta updates, minimizing bandwidth without sacrificing simulation accuracy.

* **Advanced State Compression & Packing:** Utilizes Protocol Buffer style Varints, range-bounded bit packing, dynamic fixed buffers, and unmanaged string containers to minimize replication overhead. These optimizations are automatically resolved via compile-time source generation to guarantee zero-allocation state serialization inside Burst.

* **Client-Side Movement Prediction & Reconciliation:** Predicts movement instantly on the client to guarantee a responsive feel. Upon receiving authoritative state updates, the client continuously rewinds time, reconciles to the server's absolute truth, and instantly forward-simulates all unacknowledged inputs back to the present frame.

* **Burst-Compiled Sub-Tick Hitbox Rewinding:** Utilizes historical OBB (Oriented Bounding Box) tracking and spatial hashing grids, allowing the server to rewind the physical state of the world to the exact millisecond a client pulled the trigger, completely neutralizing latency for hit detection.

* **Client-Side Projectile Prediction:** Tracks the exact server frame the client fired a projectile, instantly forward-simulating the trajectory on the server so that both client and server are 100% physically synced upon instantiation *(note: demo implementation pending)*.

* **DOTS-Driven Architecture:** Deeply integrated with Unity's `Unity.Collections`, `Unity.Jobs`, and the Burst Compiler. Memory layouts rely on strict, unmanaged data contracts ensuring blisteringly fast iteration and state serialization.

* **Zero Hot-Path Garbage Collection:** By utilizing massive pre-allocated ring buffers and generational message pooling, NetShift is aggressively designed to eliminate runtime GC spikes during active gameplay.

* **Rust Native Core:** The netcode engine is a Rust `cdylib` (`netshift_core.dll`) owning transport, area-of-interest, snapshot packing and framing, the wire protocol, lag-compensation history and rewind clamping, clock control and authority fencing. It is engine-agnostic — ticks, seconds and ids, no engine types — and this Unity runtime is one host binding of it. The core is closed, source-available to customers; this binding is MPL-2.0.

* **Transport Agnostic:** The core engine operates through a clean abstraction layer (`ITransport`), allowing developers to swap underlying socket implementations at will. It currently ships with **UDP (RustNativeTransport)**, **Steam Networking Sockets over SDR**, **Unity Relay** and **MemoryTransport**, plus a zero-allocation **MultiplexTransport** that fronts several backends on one server at once.

* **Distributed Shard Architecture (WIP):** Built with scalability in mind. The main authoritative server can assign entity ownership to headless worker nodes ("Shards"), seamlessly offloading massive AI swarms or physics calculations *(note: currently work-in-progress)*.

* **Area of Interest (AOI) & Network LOD:** Implements highly performant 2D QuadTrees, Hybrid 3D QuadTrees and 3D Octrees to dynamically cull entities outside a player's spatial awareness. Deeply integrated with Network Level of Detail (LOD) to progressively lower update frequencies for distant entities, saving massive amounts of bandwidth.

## Ideal Use Cases

### 🥇 The Ideal Use Case
NetShift is engineered for games where **milliseconds matter**, **anti-cheat is critical**, and **combat must feel perfectly responsive and fair**. 

* **Competitive First-Person & Third-Person Shooters:** (e.g., *CS:GO, Valorant, Apex Legends*). Hitbox rewinding ensures bullets hit their marks regardless of ping, and CSP makes movement feel instantly snappy.

* **Multiplayer Brawlers & Arena Combat Games:** Games that require extreme precision, fast reactions, and zero tolerance for teleporting or rubber-banding, especially when supporting more than two players where traditional peer-to-peer rollback becomes unstable.

* **Fast-Paced Action RPGs & 3D MOBAs:** (e.g., *Smite, Deadlock, V Rising*). Strict server authority prevents cooldown hacks and speed hacking, while continuous state deltas keep all players perfectly synced in chaotic team fights.

* **Fast-Paced Racing & Sports Games:** (e.g., *Rocket League*). Vehicles colliding at high speeds demand exact millisecond precision, and the snapshot/rollback model ensures physical interactions are resolved fairly without severe rubber-banding.

### 🥈 Good Fits (Potentially Over-Engineered)
These games don't strictly *require* all of NetShift's advanced anti-cheat or hitbox features, but would still benefit massively from the smooth networking.

* **Co-op PvE / Survival Games:** (e.g., *Left 4 Dead, Rust*). NetShift's distributed "Shard" architecture makes it highly viable here, as the server can offload massive zombie hordes to dedicated AI workers while still keeping player movement perfectly predicted.

* **Top-Down Twin-Stick Shooters:** Movement and shooting will feel flawless, even if extreme 3D hitbox rewinding isn't fully utilized.

### 🛑 The Wrong Tool For The Job
Thanks to Burst and Unity's Job System, NetShift is exceptionally performant. The reasons to avoid it are **architectural** rather than performance-based. NetShift enforces strict data contracts (unmanaged structs) and decouples rollback from general-purpose physics, which isn't the right fit for every genre.

* **Physics Sandboxes:** (e.g., *Garry's Mod, Besiege*). NetShift's lag compensation relies on discrete historical states (like `HistoricalOBB`) rather than generalized rigidbodies with joints, forces, and constraints. Syncing thousands of cascading physics interactions natively requires a different architectural approach (often Distributed/Client Authority) rather than strict server-side rewinds.

* **True MMORPGs (Thousands of players in one zone):** MMOs require massive world partitioning (Area of Interest management) and relaxed tick rates. NetShift’s tightly coupled tick loops and rigid snapshot broadcasting are architecturally designed for match-based or arena-sized sessions, not seamlessly replicating a dense world to 1,000+ players simultaneously.

* **Turn-Based, Strategy, or Casual Mobile Games:** (e.g., *Hearthstone, Civilization, Clash of Clans*). A deterministic tick-based simulation model is completely unnecessary here. These games are much better suited for traditional event-driven RPCs (Remote Procedure Calls) or simple HTTP request/response models to save massive amounts of complexity.

## Roadmap (Alpha & Beyond)

Because NetShift is in active development, there are several major features on the horizon:

* **Quality of Life (QoL) Components:** Building high-level wrappers and pre-made components to significantly reduce developer overhead and friction when setting up basic entities.

* **Client-Side Projectile Prediction:** Tracking exact server firing frames and forward-simulating projectile trajectories so clients and servers are 100% physically synced upon instantiation.

* **Standalone Packages:** Transitioning from a monolithic Unity project distribution to modular, standalone packages available via GitHub Releases once the architecture stabilizes.

* **Additional Benchmarks:** Expanding the benchmark suite to include more complex stress tests and scenarios (e.g., high entity counts and heavy lag compensation queries).

* **Demo Improvements:** Continuously upgrading the NetShiftDemo with more diverse gameplay examples, robust features, and comprehensive showcases of the framework's capabilities.

## License

The Unity runtime in this repository — `Assets/BATTLEOVERRIDE/NetShift/`, both LLAPI and HLAPI — is
licensed under the **Mozilla Public License 2.0**. See [LICENSE](LICENSE).

`netshift_core.dll` is **not** covered by that licence. The netcode engine is closed and
source-available to customers; the binary is redistributed here so this runtime is usable, and is
governed by its own terms.
