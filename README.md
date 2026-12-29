# AI Asset Analyzer for Unity

A local, resumable asset catalog for Unity 6. Search assets by filename, technical details, visual description or tags. Optional captions use a vision model running in LM Studio. The package is Editor-only.

**[Русская инструкция](README.ru.md)** · MIT · v0.2.1

## Install

In Unity Package Manager, choose **+ → Install package from git URL** and paste

```text
https://github.com/CodeWizaard/unity-ai-asset-analyzer.git
```

Alternatively, download the source ZIP, extract it outside the project's Assets folder and install from the extracted `package.json`. Open **Tools → AI Asset Analyzer**. Select **EN** to switch from Russian to English.

## First run

1. Choose **Prefabs**, **Visual assets**, **All assets** or **Selected files**. Selection uses files in the Project window. Select individual files, not folders.
2. Keep AI disabled for an offline technical inventory. For descriptions, start a local LM Studio server on loopback, load a vision-capable model and enable **Generate descriptions**. Click **List models** and check the loaded model ID. Only loaded instances that report vision support are listed. A session-only bearer token is optional.
3. Choose **Quiet** and a batch of 2 for a first test. Choose **Prepare queue**, then **Start**. Preparation snapshots the scope, model, UI language and AI mode. To use different ones, prepare a new queue. Existing records stay on disk.
4. Leave the window open or docked while Unity is running. **Pause** cancels the client request. After restarting Unity load the same model instance ID in LM Studio, open the window and choose **Resume** (**Start** if still at zero). Interrupted items retry from the beginning. A batch stops after the chosen number of newly processed assets. Zero processes the entire remaining queue.
5. In **Catalog**, search using space-separated terms. Each term must appear somewhere in the record. Select a result to copy its description or locate it in Project.

## Progress and exports

The four counters filter the saved catalog. **Queue** tracks the current run separately. Reviewed items include errors and skips. Use filters to inspect individual files. Upcoming work is split into **Render + AI**, metadata indexing and cached results. A different model or language can require a new render even for a described asset. **Refresh** checks dependencies without resetting the cursor.

Go to **Export → Open Descriptions.txt** for a readable list of titles, filenames and completed descriptions. The file at `UserSettings/AIAssetAnalyzer/Exports/Descriptions.txt` is regenerated on opening the tool and as captions change. Save a separate copy before editing.

Export just the described entries or the entire catalog as plain text, offline HTML with embedded previews, semicolon-delimited CSV for spreadsheets or full JSON. Search filters do not affect exports. HTML, CSV and JSON can include project paths. Review the content before sharing.

A fresh queue rechecks GUIDs, paths and dependency hashes. Matching captions are reused for the same model and language. Select **Reprocess unchanged assets** to regenerate images or change preview quality. Resume uses the existing snapshot, so prepare a fresh queue after adding or editing files. Skip advances past one item without deleting the asset. Export before replacing important results.

## Background operation

| Mode | Long edge | 3D views | Active time target | Wait before a new item if GPU load reaches |
| --- | ---: | ---: | ---: | ---: |
| Quiet | 384 px | 1 | 20% | 60% |
| Balanced | 512 px | 2 | 50% | 80% |
| Fast | 768 px | 2 | 90% | 95% |

With **3D views** set to 4 and **Longest side** set to 1024 px, the model receives four views of one 3D asset in a single request and returns one description. Materials and textures use one image each. **Batch** controls how many assets to process before pausing.

The plugin sends one request at a time. Quiet waits roughly four seconds for each second spent on rendering and inference. These are pacing targets. GPU usage can still spike to 100%. The editor and other apps may use the GPU independently. Preview generation and asset loading run on Unity's main thread and can briefly stall it. Network I/O is asynchronous.

On supported Windows/Linux NVIDIA systems the optional NVML monitor reads device load, free memory and temperature. High load or low free memory delays rendering. Cache checks and metadata indexing can continue without waiting for the GPU. A high temperature during inference cancels the client request and pauses the queue. While idle the gate waits for a 5 °C cooldown. Missing readings pause monitored jobs. Choose the correct device or turn monitoring off to use timed pacing alone. No power, clock or driver settings are changed. This is a scheduling aid, not hardware protection.

If memory is tight, open a lightweight scene and lower GPU offload **in LM Studio** before loading the model. For example, with the Qwen3.5 9B model already downloaded, the LM Studio CLI can start a loopback server and load a CPU-oriented instance.

```sh
lms server start --bind 127.0.0.1 --port 1234
lms load qwen/qwen3.5-9b --gpu off --context-length 4096 --parallel 1 --ttl 900 --identifier asset-cpu
```

Select `asset-cpu` in the window. CPU inference still uses RAM and can affect video playback. Model memory stays allocated until the server unloads the model. A server may finish an in-flight prediction after client cancellation. If a batch pauses on an HTTP error, check the selected instance, port, authentication and context, then resume.

## Coverage and privacy

- Prefabs and imported models use static mesh previews. Skinned meshes are shown in their source pose. Standalone meshes use a default material. Materials appear on a sphere. Textures use a single scaled image. Custom shaders, transparent surfaces, UI, particles, animated assets and procedural geometry can be incomplete. Preview quality depends on the active render pipeline.
- Other main assets, including scenes, scripts, animation and audio, get metadata only. The tool does not read code into prompts, play sounds or open scenes. It scans the project's `Assets` directory, excluding package dependencies. It does not instantiate the source prefab.
- Only a local endpoint at `127.0.0.1` is used. LM Studio must support `/api/v1/models` and multimodal `/v1/chat/completions` with JSON schema. The tool checks the loaded instance ID before each prediction and pauses if it is missing. To prevent automatic loads on the server itself, also turn off just-in-time model loading in LM Studio. The prompt includes the filename, mesh and material information, and JPEG views. Choose a trusted local server and model. Verify captions before use.
- Records, thumbnails, settings and the queue live under `UserSettings/AIAssetAnalyzer/`. Keep this folder out of version control. Removing it while Unity is closed resets the catalog. Search is lexical. No model or project assets are bundled.
- Entries are keyed by Unity GUID. Invalid model responses pause the current item. Unsupported previews are listed under **Errors**. Re-run a fresh queue to retry errors. A prior thumbnail may be replaced during regeneration.

## Tests

With Unity Test Framework installed, add `com.codewizaard.asset-analyzer` to the project's `testables` in Packages/manifest.json and run **EditMode** tests in Test Runner. Tests cover checkpoint persistence, cache invalidation, response parsing, search and scheduling. Test a real model separately with two assets, a batch of one and an editor restart between items.
