# SSH history parity

Direct SSH history uses the local history layout: searchable list on the left and selected run details on the right. Show pipeline, status, branch, commit, profile, image, start, duration, artifact size and remote results path. Copy buttons and opening results retain the existing SSH navigation identity. Only the connected server label appears above the history toolbar. No local-folder opening for remote paths and no new remote deletion actions.

The existing five-second SSH poll reads bounded state metadata on the server in one listing command; it does not download logs or artifact bodies. Missing old metadata is shown explicitly. Existing local history and provider launch behavior remain intact. Connected dots appear on Servers, Run, History and disappear on disconnect.
