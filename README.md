# LTX

A web app for writing LaTeX together and building the PDF. Work in progress.

## Connect Claude

Claude can read, search and edit the files of a project, create files, build the PDF and read the errors.
It cannot delete, move or rename. Others see its edits live as "Claude (your name)".

In LTX, open **Menu → Connect Claude**, enter your name and make a key. The key is shown only once.
Whoever has it can read and change all projects, so do not put it in a repository or a file that others see.

**Claude desktop app**

1. In Claude, open the settings, then Connectors. Select "Add", then "Add custom connector".
2. Enter the name `LTX` and the address that LTX shows.
3. For the sign-in choose "No sign-in" if the dialog asks. Open "Request headers" (it can be under "Advanced",
   or be called "Add extra header"). Choose the header `authorization`, paste the value and mark it as required.
4. Click "Add".

On a Team or Enterprise plan only an Owner can add a connector, and everyone then shares its key and its name.
Claude Code works with a key of your own on every plan.

**Claude Code**

Run the command that LTX shows (`claude mcp add --transport http ltx …`).

**Ending access**

"Disconnect" in the same dialog ends a key at once. A new team password ends every key.
