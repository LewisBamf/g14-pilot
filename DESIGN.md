# Design

What G14 Pilot should look and read like. Check changes against this first.

**Who it's for:** someone about to play a game, or who has just finished one, glancing for two seconds.

**The idea:** simple to use, easy to learn, complex to master. Home answers "is my laptop fine?" on one screen with no scrolling. Everything deeper sits under "More" in the sidebar, and the fiddly parts sit behind "Advanced" or "How it works".

## Look

- **Flat cards in a sidebar app.** One layer of card, no boxes in boxes, no shadows, no glow.
- **Half dials with stripes.** The striped part is what's left before the limit. This is the app's signature, so use it for anything with a limit and nothing else.
- **Dark is plum, light is warm cream.** Both must work, and so must high contrast.
- **Colour has a job:**
  - Violet: where you are and what you can press. Also the CPU in graphs.
  - Coral and amber: heat. A dial only turns coral when it's worth a look. The GPU line in graphs is coral too.
  - Green: better than usual. Never decoration.
- **Type:** Segoe UI Variable, because it's Windows' own and this is a Windows tool. Sizes 12, 13, 14, 16, 20, 28, 40. Nothing smaller than 12.
- **Corners:** 6 for small controls, 10 for buttons, 16 for cards.
- **Movement:** dials glide to a new reading, and the latest Sonos line types itself once. Nothing loops.

## Words

- Say what happened, then what to do. "The CPU is hot and its clock is being held back."
- Plain words before jargon. No long dashes, no slogans, no emoji.
- Never claim something the app hasn't measured.

## Accessibility

- Text contrast is at least 4.5 to 1, and 7 to 1 in high contrast. Outlines of controls are at least 3 to 1.
- It's a mouse app, so extra keyboard help and high contrast live in Settings under Accessibility. Every control still has a name.
