# LTX

A web app for writing LaTeX together and building the PDF. A team shares one password. Everyone sees what the
others type, and Claude can help in the same files.

## Set up on a host with Plesk

The host is a Windows server with IIS that runs ASP.NET Core 10. Plesk deploys the branch `main`, which holds
the finished releases and is written by a script.

1. For a host of your own, put its settings into `hosting/web.config`, leave the value of `LTX_SETUP_HASH`
   empty there, and put the address of the site into `tools/deploy.sh`.
2. Run `bash tools/new-setup-code.sh`. It makes the one-time setup code. Commit `hosting/web.config`; the code
   itself stays in `.local/` and is never committed.
3. In Plesk, let Git deploy the branch `main` to the folder of the site.
4. Push to `dev`. When the release is running, open the site, enter the setup code and choose the team password.
   Then delete the file with the code.

## Work on it

Run `bash tools/setup.sh` once, with internet. Then check a change with:

```bash
dotnet build Ltx.slnx
dotnet test Ltx.slnx
dotnet format Ltx.slnx --verify-no-changes
node --test "tests/js/*.test.mjs"
```

Work on the branch `dev`. After a push the release happens by itself.

## Tectonic

The PDF is built with a patched Tectonic, see [tools/tectonic/README.md](tools/tectonic/README.md). Two things do
not work with it:

- fonts installed on the computer: upload the font files to the project,
- biblatex with `biber`: use `backend=bibtex`.

## Start from a ZIP file

**New project from ZIP** in the list of projects makes a project from a ZIP file, for example one downloaded from
Overleaf. The ZIP can have at most 50 MB, its content at most 100 MB and 2,000 files and folders, and a file over
20 MB is left out.

## Connect Claude

Claude can read, search and edit the files of a project, create files, build the PDF and read the errors.
It cannot delete, move or rename. Others see its edits live as "Claude (your name)".

In LTX, open **Menu → Connect Claude**, enter your name and make a key. The key is shown only once.
Whoever has it can read and change all projects, so do not put it in a repository or a file that others see.

**Claude desktop app**

1. In Claude, open "Plugins", then "Connectors". Click "Add", then "Add custom connector".
2. Paste the address that LTX shows into "Server URL" and click "Continue".
3. Enter the name `LTX` and leave the sign-in method on "No sign-in". The warning that the server asked for
   credentials is normal: the key comes in the next step.
4. Click "Add extra header" and paste the header `Authorization` and the value that LTX shows. If you are asked,
   mark the header as required.
5. Click "Add anyway".

On a Team or Enterprise plan only an Owner can add a connector, and everyone then shares its key and its name.
Claude Code works with a key of your own on every plan.

**Claude Code**

Run the command that LTX shows (`claude mcp add --transport http ltx …`).

**Ending access**

"Disconnect" in the same dialog ends a key at once. A new team password ends every key.

## Backups

Once a day LTX copies its database to `ltx-<date>.db` and keeps the 3 newest copies. After a good backup it
removes for good what was deleted more than 30 days ago.

The backups are on the same disk as the data, so download one now and then with Plesk's File Manager.
They are in `ltx-data/backups` beside the site, or in `App_Data/ltx/backups` in the site; `/status.html`
shows which.

**Putting a backup back**

1. Stop the site in Plesk.
2. Rename the backup to `ltx.db` and move it out of `backups` into the folder above, in place of the old `ltx.db`.
3. Remove `ltx.db-wal` and `ltx.db-shm` there.
4. Start the site.

The password and the Claude keys of that day are back, so change the password.
Everybody reloads the page.

Never delete `App_Data/ltx-data.txt`.
