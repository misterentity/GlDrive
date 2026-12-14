# GlDrive Cleanup

This Windows desktop tool uses the GlDrive cleanup scanner and its approval checks in a separate process. It reads local library and download locations from GlDrive's settings and honors protected titles. It does not start the GlDrive desktop service, modify connection settings, or interrupt an existing transfer queue.

Open **Storage & recovery** to see drive usage, select a space goal, or filter by Plex watch history. Growth estimates require at least 24 hours of samples. Select files with Ctrl or Shift and choose **Review selection**. The account on the configured Plex server must have an exact matching path. Uncertain and partially played items stay out of the watched and unwatched filters. Watched seasons use the episodes currently in Plex.

**Quarantine** renames selected media in place and saves recovery records under the current Windows account. This hides the files from media players. No space is freed until you permanently delete them. To recover a file, choose the same folder, open **Storage & recovery → Quarantine**, select it and choose **Restore**. Keep the .glhold files and recovery records together on this PC. Restore stops if a file already occupies the old path.

Open **GlDrive.Cleanup.exe** with the .NET 10 Desktop Runtime installed. On startup the app scans the first available configured folder. To change the scope, select a location or **Browse**, choose a category, then click **Scan**.

- **Other editions** lists possible alternatives based on the title and year or episode. Select a row to see the proposed retained path. Resolution, HDR, audio tracks and cuts can differ. Check the version to remove.
- **Possible duplicates** matches sizes and samples. **Select copies** selects only these candidates, up to 100. The PC checks all bytes before deleting any duplicate. If files differ, it stops the batch.
- **Sample clips** matches file and folder names. Verify each release has a complete playable file.
- **Old media** uses modification time, starting at 30 days. It does not reflect watch history.
- **Largest media** lists eligible media by size. **Suggested cleanup** also includes editions, possible copies, samples, media modified at least 90 days ago and files of 5 GiB or more.
- **Archives beside media**, **Empty subfolders** and **Thumbnail caches** use the existing folder cleanup categories.

**Keep best version** starts a review of matched editions only. It uses the current filter and keeps whole groups together within the 100-file limit. Start with no boxes checked. To compare a mixed batch instead, check the editions and other files you want to review, then choose **Compare checked**. **Exclude other files** keeps unrelated items out of the deletion.

By default, the recommendation prefers higher resolution, then remux, then larger size. On this PC, change the order of preference using **Storage & recovery → Keep best version**. The selected resolution, dynamic range and audio format take priority in that order. Exact ties stay on disk unless you choose. Inspect the cut, language, HDR and Dolby Vision tags. With three or more editions, extra files can stay if the PC could not verify a direct comparison with your chosen version. Choose **Keep this version**, **Keep both** or **Keep all** to override the suggestion. **Delete permanently** shows the final count and size before permanent deletion. **Quarantine** offers a reversible alternative for media files. Displayed file sizes use decimal units like the iPhone. Size filter thresholds are in MiB and GiB.

Highlighting a row shows its details. Checking the box adds it to the review. Changing filters keeps your checks within the scan. **Add shown** adds matching items up to the batch limit. Pick competing editions individually. **Checked only** shows all your selections, including hidden ones. Uncheck items to keep or use **Clear** to start over. Changing the folder or category or scanning again clears the selection. A partial scan means you should scan a smaller folder. Review every path before confirming permanent removal. A failed or canceled operation may be partial, so scan again before retrying.

## Development

Build the project from the repository using the .NET 10 SDK on Windows. The Debug build accepts `--test <output-directory>` to run the UI checks, remove a disposable sample file and save a preview. The test command is excluded from the Release build.

```powershell
dotnet publish tools/GlDrive.Cleanup/GlDrive.Cleanup.csproj -c Release -r win-x64 -p:SelfContained=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None
```
