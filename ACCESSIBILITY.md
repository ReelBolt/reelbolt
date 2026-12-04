# Accessibility

ReelBolt is an open-source platform (AGPL-3.0) for making and editing videos with AI. You can use it hosted at reelbolt.ai or run it yourself. It has four user-facing surfaces:

- the **marketing site** at `/`, with what ReelBolt is, pricing, the blog and the legal pages;
- the **dashboard** at `/app`, with projects, files, workflows, agents and settings;
- the **documentation** at `/docs`, the user guide;
- the **video editor** at `/app/editor`, and the **picture (thumbnail) editor** in the dashboard.

We want everyone, including people with disabilities and people using assistive technology, to be able to read, navigate and use these surfaces, and to contribute to the project. This document explains what we work toward, what we ask of contributors, and how to report a barrier.

It is a statement of intent and of known limitations, not a claim of conformance. ReelBolt is in public alpha: features may change and there is no service-level guarantee.

## Priorities

- **Accessibility target:** we work toward [WCAG 2.2 Level AA](https://www.w3.org/TR/WCAG22). This target guides our work but is not a claim of verified conformance.
- **Keyboard support:** on the marketing site, the dashboard and the documentation, interactive elements should be reachable and operable with a keyboard alone, with a visible focus indicator and a logical tab order. The video editor has a keyboard command set for editing, described under Known limitations.
- **Screen reader support:** we aim for semantic HTML, landmarks and a logical heading hierarchy, and for controls with accessible names, so the pages can be navigated with VoiceOver, NVDA, JAWS and similar tools.
- **Readable content:** plain language where possible, descriptive link text, sufficient colour contrast, real lists and headings, and alternative text for images.
- **Language:** pages declare their language (`lang`), and the dashboard also declares text direction, so assistive technology pronounces them correctly. The interfaces are available in English and Italian.
- **What ReelBolt does for accessibility:** ReelBolt can add captions and subtitles to your videos, burned in and as SRT and VTT files; translate subtitles into another language; transcribe speech; and dub a video into another language. These are product features. How well they work depends on the transcription, chat and voice providers your workspace uses, and on the source audio.

## Contributor expectations

If you contribute code or content, please keep these guardrails so we do not regress:

- **Testing**
  - For a user-interface change, do at least one keyboard-only pass:
    - tab order is logical, with no jumps and no traps, and reaches every interactive control;
    - a visible focus indicator is always present and has enough contrast;
    - every action works by keyboard (Tab and Shift+Tab, Enter, Space, and arrow keys where they are expected);
    - focus can move into and out of dialogs, menus, popovers and the editor.
  - Spot-check new components with a screen reader:
    - you can navigate by headings and landmarks;
    - controls have accessible names that match their action or field;
    - custom controls expose their role and state, including toggled, expanded and selected;
    - lists are announced as lists;
    - dynamic updates such as errors, status changes, validation and toasts are announced where needed;
    - reading order is logical.
  - For the video editor, the end-to-end suite includes an axe-core check that fails on serious or critical violations in the editor's page chrome. The WebGL picture is excluded, because axe cannot read a canvas.
  - An automated tool such as [axe DevTools](https://www.deque.com/axe/devtools/) or the [GitHub Accessibility Scanner](https://github.com/github/accessibility-scanner) is a useful extra pass. We ask for it, but our continuous integration does not run it on the whole product.
- **Documentation and content**
  - Keep a logical heading hierarchy; do not skip levels.
  - Use real headings, lists and list items, not text formatted to look like them.
  - Use unique, descriptive link text; avoid "click here" and "read more".
  - Give images meaningful alternative text, and add a text alternative near complex diagrams. The [W3C alt Decision Tree](https://www.w3.org/WAI/tutorials/images/decision-tree/) is a good guide.
  - Give tables column and row headers.
  - Provide captions and a transcript for videos.
  - Do not use colour as the only way to convey meaning.
  - Check that content reflows without loss at 200% zoom and at narrow widths.
- **Continuous integration**
  - Both frontends run `npm run lint`, which turns on the `eslint-plugin-jsx-a11y` rules in the Next.js core-web-vitals set, including alternative text on images. A failure blocks the merge.
  - The editor's test suite fails if any text in the editor is set below 12 px.
  - The editor test suite also requires every keyboard action to be either a touch control or a documented keyboard-only reason, so a new action cannot be added without that decision.
  - If a check flags something you believe is a false positive, explain why in the pull request.

## Reporting accessibility issues

If you meet a barrier, please tell us. We treat accessibility reports as expertise, not complaints. If a report involves anything personal, or anything about disability or health, email **support@reelbolt.ai** privately instead of opening a public issue.

1. Email **support@reelbolt.ai**, or use the contact page on the site if you are using the hosted service at reelbolt.ai.
2. Or open an issue in this repository, choosing the **Accessibility barrier** issue template. Issues and their attachments are public and permanent.
3. Include, when you can:
   - what you were trying to do, and what went wrong;
   - the page or screen, by path or name (for example `/app/editor`, "Dashboard → Settings", the marketing site or the docs), never a full address with a query string or a reset or invite link;
   - steps to reproduce;
   - your operating system, browser and assistive technology, with versions (optional);
   - a screenshot or recording, only if you are comfortable making it public; remove passwords, tokens, customer names, email addresses and anything else personal, and crop it to the relevant part;
   - a severity, using the scale below.

You never need to tell us your disability, a diagnosis or any other personal information.

### Severity

- **Critical:** prevents you from completing a core task (for example, you cannot sign in, or cannot read a page you need).
- **Serious:** significant difficulty, but you found a workaround.
- **Moderate:** an annoyance, or an inconsistent experience.
- **Minor:** a small issue with little impact on usability.

We may confirm or adjust the severity while we triage; you do not need to get it exactly right.

### How we respond

- We acknowledge your report promptly, respectfully and constructively, as a contribution.
- We do not ask you to disclose a disability or a diagnosis.
- We explain the next steps, any known limitation, and anything that depends on a third party.
- Where we can, we offer a workaround while a fix is in progress.
- We tell you when the status or the expected timeline changes.
- We may ask you to confirm that a fix removes the barrier before we close the report.
- We thank you for helping.

### Resolution expectations

After triage we give each report a severity, an owner and a target date.

- **Critical:** resolve within 30 days.
- **Serious:** resolve within 60 days.
- **Moderate:** resolve within 90 days.
- **Minor:** resolve within 90 days.

These targets begin at triage. If we cannot meet one, we explain the delay, share any workaround, and give a revised date.

They cover the ReelBolt code in this repository. They are not a service-level agreement for an instance you self-host, for the uptime of reelbolt.ai, or for the third-party model and media providers a workspace connects.

## Ownership and maintenance

Accessibility is owned by the ReelBolt maintainer.

### Responsibilities

The maintainer is responsible for:

- triaging accessibility reports;
- tracking accessibility work and known barriers;
- sharing status updates, and escalating unresolved accessibility risks;
- keeping this statement current.

We review this statement at least once a year, and whenever a user-facing surface changes materially. If the maintainer role passes to someone else, these responsibilities pass with it.

## Supported environments

We have not published a supported-browser list. The marketing site, the dashboard and the documentation are ordinary web pages intended for current versions of the mainstream desktop and mobile browsers.

- **Video editor:** the live preview uses WebGL2 and WebCodecs. Without them the picture falls back to a plain video preview; editing still works, but some live effects are shown only in the rendered result.
- **What we test:** the editor's end-to-end suite runs in desktop Chromium and in Android (Chromium) and iOS (WebKit) emulation. A real iOS Safari device check for WebGL2 recovery after a memory warning is still open.
- **Assistive technology:** we have not yet completed a screen-reader evaluation across the four surfaces. Treat support for VoiceOver, NVDA, JAWS and TalkBack as unverified for now; it is listed as an open limitation below.
- **Out of scope:** the desktop runner application and the HTTP APIs are not covered by this statement.

## Known limitations

These are barriers we know about. We would rather name them than suggest they are not there.

- **The video editor's picture is a WebGL canvas, and the editor is visual.** A screen reader cannot read the picture itself. Judging a result relies on looking at the rendered output and, where they were generated, its captions, subtitles or transcript.
- **Editing in the video editor is keyboard-operable.** You can trim by typing In, Out and Duration values as well as by dragging; cut at the playhead; nudge, move between tracks, copy, paste, duplicate, delete and lift; and the on-canvas mask, reframe and corner-pin handles can be moved and resized with the arrow keys. Dragging a clip or a trim edge is the natural way, but nudge and the move-between-tracks commands do the same job, and every timeline gesture also has a button in the editor's clip menu.
- **The picture (thumbnail) editor needs a pointer to resize or rotate a layer.** You can move a layer with the arrow keys and reorder layers with buttons and a menu, but resizing and rotating a layer currently need a drag.
- **The phone editor is a reduced surface.** Every gesture has a button path and the clip strip is labelled for screen readers, but the Compose page is not offered on a phone, and some animated channels are read-only there. Make those changes in the desktop editor.
- **We have not completed a full screen-reader audit.** The dashboard's more complex controls, such as timelines, graphs and colour wheels, may not expose all of their state to assistive technology.
- **Not every page has been reviewed individually.** The marketing site and the dashboard have many pages, and we have not checked each one by hand.
- **Self-hosted instances vary.** On an instance you run, the operator controls the deployment, configuration and model providers. This statement describes the product as shipped.

If you meet anything else, please report it through the route above.

## Feedback

Accessibility is an ongoing practice, not a one-time fix. If you have a suggestion for this statement or for how we work, open an issue or a pull request. To report an active barrier, use [Reporting accessibility issues](#reporting-accessibility-issues). Thank you for helping make ReelBolt usable by more people.
