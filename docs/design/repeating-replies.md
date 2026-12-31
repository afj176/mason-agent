# Replies that repeat themselves, and models squeezed too far

Qwen3.5-4B at UD-IQ2_XXS (2.4 bits in its layers) was asked to "build me a hunting permit site". It wrote one sentence over
and over for as long as its context lasted, and the card had said "Enough for coding sessions". Two rules follow, the same on
Windows, macOS and Linux, in the app and in `mason`.

## 1. A reply that repeats itself is stopped

After two copies of a line such a model writes the line again with a chance of a third, after twenty with 96%. It does not
get out by itself, and the reply may be as long as the context.

**What counts.** While a reply arrives, Mason looks at its last 12,000 characters each time 400 more are there. The end of
the text repeats when it is made of copies of one piece. The shortest such piece counts, in at least 4 copies and 800
characters together.

| Text | Stopped when the end repeats for |
|---|---|
| Thinking, and the words of a coding session | 800 characters in 4 copies, with 12 letters or more in the piece |
| What may be written on purpose: tool arguments, an answer in Chat, a reply in JSON | 4,000 characters in 20 copies |

A piece with fewer letters (a ruler, a row of zeros) follows the second line everywhere. Letters are A–Z, a–z, U+00C0–U+1FFF
and U+3040–U+D7FF; characters are UTF-16 units. The same call with the same arguments five times in one reply counts too:
nothing can have changed between them. How the text was cut into pieces on its way makes no difference.

Over 8,534 source files the second line stopped at one: a test file with 4,138 copies of one letter.

**What happens in a coding session.** The connection is closed, which ends the work on the server. The reply is thrown away,
so the model never reads its own loop, and the step is asked again with a note and a repeat penalty of 1.18, as after a reply
that can't be read. The ledger gets "Stopped a loop". The third such reply in a row ends the run as "Model looped", with what
was done so far kept. With the assists off, a switch only Windows has, the first one does.

**In Chat** nothing is asked again. Chat says "The model kept repeating itself, so Mason stopped the reply. Try again, or
choose another model." What stays is what stays of any answer that was not finished. On Windows that is its text, here up to
the end of the first copy, to the end of that line or sentence, and it is left out of later messages. On macOS and Linux it
is the question alone.

**A summary** of the conversation that repeats itself counts as one that was cut off.

`shared/tests/repeating-replies.json` holds the cases every platform runs.

## 2. A model that is squeezed too far says so

Few bits alone say little. Qwen4-35B at 2.1 bits in its layers did what it was asked in Mason, Qwen3.5-4B at 2.4 could not
add 17 and 26 and stop. A small model has nothing to spare.

A GGUF is squeezed too far when it has **fewer than 10 billion numbers and fewer than 3 bits for each in its layers**. Both
are counted from the file's own list of tensors; the token tables are left out, because they are kept sharper and hide how
far the rest went. So are tensors in a ternary or one-bit type (TQ1_0, TQ2_0 and ggml's 41 and 42): a model like Bonsai was
trained that way, which is not squeezing. A type Mason doesn't know is left out too. When the list can't be read, or nothing
of it is left, nothing is said.

One file's list also tells about the other builds of the same model: they hold the same numbers, in as many more or fewer
bits as the file is larger or smaller. That is an estimate: Qwen3.5-4B's UD-IQ2_XXS (2.4 bits) comes out at 2.8 from the
4-bit file's list, and a build close to 3 bits can fall on either side until its own list was read. What was kept from a list
before these numbers were counted is read again.

The coding line of the card, of a build in Discover and of `/models` then reads **"Squeezed too far to follow instructions.
Try a 4-bit size."** in the warning colour, whatever the context. It takes the place of the note about very low precision,
which went by the bits alone. The model can still be loaded and used.
