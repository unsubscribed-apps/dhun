# Security

Dhun runs a keyboard hook, reads the clipboard and the focused field, and keeps API keys, so security reports matter.

Please don't open a public issue for a security problem. Use **Report a vulnerability** on this repository's Security tab: it reaches me privately.

Worth reporting: any way Dhun could paste into the wrong window, leak a transcript or an API key (in logs, crash files or the clipboard), read from password fields, private browser windows or password managers, or make a terminal run something.
