# Haakony Toolbox

## Keep the blog post up to date

The app is described in a published post on haakony.no:
https://haakony.no/posts/haakony-toolbox (post id 30, slug `haakony-toolbox`), edited through the haakony.no MCP
server (`get_post`, `update_post`, `create_upload_link`).

When a change adds a user-visible feature, changes what a feature does, changes the tech stack, or changes how data
is handled (anything that touches the network, files written, what is recorded or kept), update the post as part of
finishing that work:

1. Read the current post with `get_post` and change only the parts the work affects, with `body_edits`:
   - **What it does**: one subsection per tool, with its shortcut and options.
   - **Privacy: everything stays on the PC**: must stay true. Check the code before writing a claim (for example,
     grep for `HttpClient` to confirm what talks to the network). Any new network access, file, or kept data is
     described here.
   - **The stack**: libraries, models and runtimes, with versions where they matter.
2. Keep the post's style: plain first-person English, short sections and bullet lists, facts about the app only.
   Don't invent personal details or experiences for the author, and don't add a longer "What I learned" section:
   it stays the single line it is.
3. Add a screenshot only if it shows the new feature, and check it shows no username, personal path or private
   data before uploading.
4. The post is public: show the user the planned changes and get their OK before calling `update_post` on it. Never
   change its status, visibility or slug unless asked.

Bug fixes, refactors and internal changes that users can't see don't need a post update.
