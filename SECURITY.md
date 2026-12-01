# Security Policy

## Supported Versions

Security fixes are released as a patch on the latest minor line (2.x.Y), containing only the fix. For
vulnerabilities rated High or Critical, the immediately previous minor line also receives the fix if it was
superseded less than 30 days ago. Older lines receive no backports; advisories list the first patched version of
each line.

## Reporting a Vulnerability

If you discover a security vulnerability in Verbara.Sdk, please report it responsibly.

### How to Report

Use GitHub's private vulnerability reporting:

1. Go to the [Security tab](../../security) of this repository
2. Click "Report a vulnerability"
3. Provide a detailed description of the vulnerability

### Response Timeline

- **Acknowledgment:** Within 48 hours
- **Initial assessment:** Within 5 business days
- **Fix timeline:** Depends on severity (critical: ASAP, high: 2 weeks, medium: next release)

### Coordinated Disclosure

- Do not publicly disclose the vulnerability until a fix is available
- We will credit reporters in the CHANGELOG (unless anonymity is requested)

### Scope

This policy covers all packages in the Verbara.Sdk family:
- Verbara.Sdk.* (MIT licensed, nuget.org)
- Security issues in dependencies should be reported to the respective maintainers

### Not in Scope

- Asterisk PBX itself (report to [Asterisk Security](https://www.asterisk.org/security))
- Configuration issues in user deployments
