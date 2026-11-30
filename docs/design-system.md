---
title: "Altivane design system"
description: "Design tokens, typography and component usage for the reviewer interface."
---

## Purpose

This page describes how the reviewer interface is styled so that new work stays consistent. The single source of truth is [`frontend/src/styles/tokens.css`](../frontend/src/styles/tokens.css). Stylesheets reference its `--av-*` variables and contain no colour literals and no raw type, spacing, radius, shadow or duration values.

## Where things live

| File | Role |
|---|---|
| `frontend/src/styles/tokens.css` | Every token, with the dark theme overrides under `:root[data-theme='dark']` |
| `frontend/src/styles/app.css` | Base styles, shared components, sign-in, top bar, journey board, case journey |
| `frontend/src/hangar/hangarMode.css` | 3D hangar chrome (not the scene; scene colours are in `theme/altivaneTheme.ts`) |
| `frontend/src/agents/agents.css`, `showcase/showcase.css`, `journey/dataFlowWalkthrough.css` | Feature screens |
| `frontend/src/theme/altivaneTheme.ts` | Fluent theme for the provider and the Showcase tab list; its font matches `--av-font` |

## Colour

Brand navy and green, plus three actor colours that carry meaning and must not be reused decoratively.

| Role | Token | Use |
|---|---|---|
| Page, surface | `--av-page`, `--av-surface`, `--av-surface-2` | Page background, cards, inset areas |
| Text | `--av-text`, `--av-text-2` (alias `--av-muted`), `--av-text-3` | Primary, secondary, meta text |
| Border | `--av-line` (alias `--av-border`), `--av-line-strong`, `--av-line-control` | Dividers, button outlines, input outlines (3:1) |
| Accent | `--av-accent`, `--av-accent-hover`, `--av-accent-soft`, `--av-on-accent` | Primary buttons, selected states |
| Success | `--av-success`, `--av-success-soft` | Passed, released, accepted |
| Warning | `--av-warning`, `--av-warning-soft` | Waiting on a person |
| Danger | `--av-danger`, `--av-danger-soft` | Blockers, returns, errors |
| AI actor | `--av-ai`, `--av-ai-soft` | Steps and output from an AI specialist |
| Human actor | `--av-human`, `--av-human-soft` | Steps a person decides |
| Rules actor | `--av-rules`, `--av-rules-soft` | Automated, deterministic steps |
| On navy | `--av-on-navy`, `--av-on-navy-2`, `--av-navy-wash*`, `--av-*-on-navy` | Top bar, hero, hangar stage |

Text tokens meet WCAG AA (4.5:1) on the surfaces they are paired with, in both themes. Use `--av-green-strong` for green text and `--av-accent` for green fills: in the dark theme they differ so white text on a fill keeps its contrast.

## Typography

The interface uses Segoe UI when available and falls back to system sans-serif fonts. Use `font-variant-numeric: tabular-nums` for counts, amounts and dates that line up.

| Token | Size | Use |
|---|---|---|
| `--av-text-xs` | 12px | Meta, labels, badges |
| `--av-text-sm` | 13px | Secondary text, dense controls |
| `--av-text-md` | 14px | Body, buttons, inputs |
| `--av-text-lg` | 16px | Lede, card titles |
| `--av-text-xl` | 20px | Section and panel titles |
| `--av-text-2xl` | 28px | Page titles, KPI values |
| `--av-text-display` | 44px | Sign-in headline and case hero only |

Weights: `--av-weight-regular` (400), `-medium` (500), `-semibold` (600), `-bold` (700). Body line height is `--av-leading` (1.5); headings use `--av-leading-tight` (1.2).

## Spacing, radius, elevation, motion

- **Spacing:** `--av-space-{2,4,6,8,10,12,16,20,24,32,40,48,64}`. The scale is 4px based; 2, 6 and 10 exist for dense controls and chips. Borders and hairline gaps stay at 1px.
- **Radius:** `--av-radius-s` (6px, controls), `--av-radius-m` (10px, cards), `--av-radius-l` (16px, panels), `--av-radius-pill`.
- **Elevation:** borders do most of the work. `--av-shadow-1` for panels and cards at rest, `--av-shadow-2` for hover, `--av-shadow-3` for menus and floating panels.
- **Motion:** `--av-duration-fast` (150ms) and `--av-duration` (200ms) with `--av-ease`, on state changes only. The two looping animations (current gate, active upload stage) signal live status. `prefers-reduced-motion: reduce` disables all of it.

## Components

- **Buttons:** `.av-button` with `-primary`, `-secondary`, `-ghost`, `-inverse`, plus `-small` and `-block`. Height is `--av-control-h` (40px), small is `--av-control-h-sm` (32px). The hangar's `.hangar-btn` and the bare buttons inside `.av-agents`, `.av-showcase` and `.av-data-flow-controls` follow the same sizes and states. Use one primary button per view.
- **Fields:** wrap an input or textarea in `.av-field`; the label text is the wrapper's text.
- **Choices:** `.av-segmented` with `.av-segment` for radio groups; toggle buttons use `aria-pressed` and get the accent-soft selected style.
- **Status:** `.av-actor-*` and `.av-wait-*` for who acts, `.av-pill-*` and `.av-severity-*` for outcome, `.av-outcome-*` for a step result, `.av-notice-alert` for errors.
- **Containers:** `.av-panel` (with `-head`, `-body`, `-foot`) for the main work area, `.av-empty` for empty states, `.av-loading` for loading text.
- **Focus:** every focusable element gets a 2px outline in `--av-focus-color`. Navy surfaces set that variable to white. Do not remove outlines or replace them with a shadow.

## Rules for new work

1. Add a token before adding a literal. If a value is used once and has no role, question the value.
2. Keep actor colours for actors.
3. Check both themes and 375px, 768px and 1440px.
4. Tests in `frontend/tests` read some CSS and theme values as contracts. Search there before renaming a token or selector.

## Implemented navigation

The implemented interface uses the `--av-*` tokens above and a 64px top bar with pill navigation.
