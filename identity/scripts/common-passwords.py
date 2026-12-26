#!/usr/bin/env python3
"""Builds identity/password-blacklists/common-passwords.txt, the realm's passwordBlacklist.

The sources are two SecLists files (MIT, see identity/password-blacklists/LICENSE.SecLists):
Passwords/Common-Credentials/Pwdb_top-1000000.txt and 100k-most-used-passwords-NCSC.txt. The list keeps
what the rest of the policy allows (10 to 128 characters, UTF-8, no control characters, no spaces at
either end), in lower case because Keycloak compares in lower case, sorted and without duplicates.

    python3 -I identity/scripts/common-passwords.py Pwdb_top-1000000.txt 100k-most-used-passwords-NCSC.txt
"""
import pathlib
import sys
import unicodedata

OUT = pathlib.Path(__file__).resolve().parent.parent / "password-blacklists" / "common-passwords.txt"


def allowed(password):
    return (10 <= len(password) <= 128 and password.strip() == password
            and all(unicodedata.category(c)[0] != "C" for c in password))


def main(sources):
    if not sources:
        sys.exit(__doc__)
    passwords = set()
    for source in sources:
        for line in pathlib.Path(source).read_bytes().splitlines():
            try:
                password = line.decode("utf-8")
            except UnicodeDecodeError:
                continue
            if allowed(password):
                passwords.add(password.lower())
    OUT.write_text("".join(p + "\n" for p in sorted(passwords)), encoding="utf-8", newline="\n")
    print("%s: %d passwords" % (OUT, len(passwords)))


if __name__ == "__main__":
    main(sys.argv[1:])
