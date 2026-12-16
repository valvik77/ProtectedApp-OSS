# Security model

> **English** | [Español](SECURITY-MODEL.md)

## Purpose

ProtectedApp helps a Windows user password-protect selected desktop applications
and keep files in encrypted vaults. Guardian enforces the configured rules even
when the management window is hidden.

## Explicit limits

ProtectedApp is not an antivirus, a vulnerability scanner, or a tool designed
to identify, exploit, or bypass security controls. It is also not a boundary
against a local administrator, `SYSTEM`, malware already running with equivalent
privileges, or physical access to the computer. It complements—not replaces—
BitLocker, Secure Boot, Windows accounts, backups, and App Control/WDAC policies.

Application protection controls access from a normal Windows session. Locking can
close protected processes, so unsaved work in an external application can be
lost. The product warns before lock actions and provides removal through the
official installer. A local installation without an Authenticode signature is
pinned to the hash of Guardian, Gate, and the application. It cannot replace an
installation that was already signed, and an altered signature is still rejected.

Executables and Python scripts are blocked before the file starts. A `.bat` or
`.cmd` script is stopped by process monitoring after Windows has already begun
running it, so a very short script can finish before that suspension. For a
flow that must not run at all, use an executable or a Windows App Control policy.

## System changes

Installation can register the Guardian Windows service, a recovery task running
as `SYSTEM`, optional Explorer integrations, and the Dokany runtime required for
vault virtual drives. The application diagnostics verify these components, their
paths, and their permissions. The official uninstaller removes ProtectedApp's
own components; Dokany is retained when it may be shared with other software.
[System mechanisms](SYSTEM-MECHANISMS.en.md) explains why each mechanism is
needed, how far it is limited, and how to inspect or remove it.

## Data and network

Vaults use authenticated encryption. A vault password does not turn the computer
into an isolated environment or recover data exposed before the vault was
locked. Editable mounts persist recovery state in a `PAVJ001` AES-GCM journal
bound to that vault's identity and data key. It contains metadata and only the
modified 64 KiB blocks; large changes fall back to the established encrypted
full journal. The primary container is replaced only after a verified atomic
commit, and changing credentials or restoring a backup is refused while a
journal is pending.

Deleting a file on an editable drive retains the entry in a reserved area
inside the same encrypted container until that vault's recycle bin is emptied.
This is deliberate — it makes a mistaken delete undoable — but it is worth
being explicit about: **a deleted file is still inside the container, and still
encrypted, until the bin is emptied**, so the size does not drop and the
content remains present to anyone who knows the password. Someone deleting
something so that it ceases to exist must empty the bin, which requires the
master password, and the vault reclaims the space on the next commit. The
reserved area is not reachable from the mounted drive, not even with the exact
path of a retained entry, and nothing in it is written to disk decrypted; it is
not, however, a secure erase of the underlying sectors, which ProtectedApp does
not perform in any case.

The local application state and optional webhook secrets receive Windows
DPAPI protection appropriate to the component that uses them. Optionally,
**TPM protection for configuration and rules** encrypts local state with a random key wrapped
by a non-exportable RSA key in that user's TPM on that computer. It does not
modify vaults or their passwords. It is not a migration or recovery mechanism:
export a configuration backup before resetting the TPM, reinstalling Windows,
or changing the motherboard. After any of those operations, restoring the
backup or setting up ProtectedApp again may be required.

A vault can optionally be bound to this computer's TPM. Its data key can only
be unlocked by combining the vault password with a secret recovered through a
non-exportable TPM RSA key. Enabling it retains the earlier portable version as
`name.pavault.tpm-recovery.pavault`; keep that copy outside the computer before
TPM, Windows, or hardware maintenance. TPM protection is not a boundary against
a local administrator and does not replace backups.

ProtectedApp includes no telemetry. Possible network traffic is limited to the
HTTPS tamper-alert webhook explicitly configured by the operator and the OCSP/
CRL queries Windows may make while checking revocation for the Authenticode
signature of a manually selected installer. The application does not download or
install updates automatically.

## Release integrity

Official releases are built by GitHub Actions, pass builds, tests, dependency and
repository audits, and are published with hashes. Public signing keys are never
stored in the repository or development computers. See the [Code signing
policy](CODE-SIGNING-POLICY.en.md) and [SIGNING.en.md](SIGNING.en.md) for signing and
approval details.

## Reporting issues

Report vulnerabilities according to [SECURITY.en.md](SECURITY.en.md), not in
public issues containing exploitable details or secrets.
