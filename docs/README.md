# myDot documentation

## Standards followed

Architecture is documented with **arc42** (the 12-section template) and **C4** diagrams (context, container, component) written as Mermaid so they render on GitHub and diff as text; chosen because they are widely used, tool-free and fit a small two-process desktop system. User documentation follows the task-oriented structure of **ISO/IEC/IEEE 26514** (audience and purpose stated, procedures as numbered steps with their result, troubleshooting by symptom, concepts kept apart from tasks). Code comments use each language's own convention: **XML documentation comments** (`///`) for C# and **JSDoc** (`/** */`) for the Node runtime, with a short purpose header at the top of every source file. Comments describe real behavior and are not a place for history or personal data.

## Map

| Document | Audience | Content |
|---|---|---|
| `USER-GUIDE.md` | Anyone using myDot | Install, daily use, voice and listening, privacy, updates, settings, troubleshooting. |
| `ARCHITECTURE.md` | Developers and maintainers | arc42 guide: context, building blocks, runtime flows, deployment, data locations, decisions, risks. |
| `FEATURES.md` | Developers and testers | Every feature: what, how to use, manual test, automated test. |
| `ENGINES.md` | Developers | Engines, editions, computer control, screen look. |
| `CLAUDE-ONBOARDING.md` | A worker on the Claude edition | Onboarding notes. |
| `..\CONTRIBUTING.md` | Contributors | Release flow and rules. |
| `..\Install-MyDot.ps1` | Anyone setting up a PC | Installer (see the user guide). |

## Standing rule

A change that adds or alters a feature, dependency, model, setting file or setup step must, in the same change, update `FEATURES.md`, `Install-MyDot.ps1` where a new machine would need it, and `ARCHITECTURE.md` or `USER-GUIDE.md` where structure or user-visible behavior changed. New public C# types and members get XML doc comments; new runtime functions get JSDoc.
