# Faster replies

llama-server can write several tokens in one step when something guesses them first: the model checks a guess in one go
and keeps the part it would have written itself. The reply is the same, only sooner. Three things follow, the same in the
app and in `mason` on Windows, macOS and Linux. Nothing is asked and nothing has to be switched on.

Measured in Mason for Windows with Qwen4-35B-A3B at UD-IQ1_S and Qwen3.5-4B at UD-Q4_K_XL on an RTX 5090 Laptop, at 32K
(tokens a second, single runs; the 4B on the processor with the engine alone):

| | Rewriting a file | A new page |
|---|---|---|
| 4B, all on the card | 180 → 899 | 186 → 194 |
| 4B, on the processor | 25 → 64 | 26 → 24 |
| 35B, all on the card | 169 → 485 | 174 → 262 |
| 35B, on the processor | 25 → 60 | 30 → 35 |
| 35B, placed for a 6 GB card with 5.5 GB free | 37 → 149 | 38 → 91 |

## 1. Guessing from the conversation

A coding session writes much of what it has just read: a file with one line changed, the same tool call for the next file.
Every GGUF model starts with `--spec-type ngram-mod`: when the last 24 tokens were there before, what came after them is the
guess. It needs no file and no graphics memory. Text that only looks like something before it is guessed wrongly and thrown
away; six such runs were between 5% slower and twice as fast.

## 2. The model's own prediction layers

Some models are published with one or more layers that predict the tokens after the next one (MTP). Whether a file has them
is read from the file: `<architecture>.nextn_predict_layers` is above 0, smaller than the number of layers, and the list of
tensors has some with `.nextn.` in their name. Its name and its publisher don't matter. The header alone is not enough: many
files keep the number and leave the layers out, and the engine refuses to start when it is told to use what isn't there.

Such a model starts with `--spec-type ngram-mod,draft-mtp`. The engine takes a guess from the conversation when it has one,
and else from these layers.

**What they take**, beside the model:

- the weights of the last `nextn_predict_layers` layers,
- the conversation of those layers, as the header gives it,
- working memory: micro-batch × embedding length × 128 bytes (256 MB for the 35B, which took 225 to 314).

`llama-fit-params` can't be asked about them, so they are added to its figure too.

**The model comes first.** Prediction layers are used when:

- the whole model fits on the graphics chip with them and the reserve is still free. A model that fits only without them
  stays whole and does without;
- the model is split anyway. Then a little more of it goes to system memory to make room for them, which is still faster.
  On a Mac, where all memory is one, a model with layers placed by hand follows the first rule;
- it runs on the processor, and system memory has room for them and the reserve.

So they never make a size too big, and no size, label or question on the card changes because of them. The memory line shows
what the model takes with them.

## 3. Splitting a model with experts

In a mixture-of-experts model nearly all the weights are experts, and each token uses only a few of them. When such a model
doesn't fit on the card, all its layers and the whole conversation stay there (`-ngl 999`), and the experts of the first
layers go to system memory: `--n-cpu-moe N`, with the smallest N that fits. The same model in the same 5.4 GB wrote 81
tokens a second this way and 40 with whole layers moved.

- Expert tensors are `blk.N.ffn_(up|down|gate|gate_up)_(ch|)exps`, as the engine's own option picks them. What N layers of
  them weigh comes from the list of tensors; it was the engine's own figure to the megabyte at six values of N.
- When not even all experts in system memory are enough, whole layers go there as before.
- **Only on one card with its own memory.** Several cards share the layers the engine's own way, which doesn't know that
  some of them became small. A chip that shares the computer's memory gains no room by it. Both keep whole layers, as does a
  Mac, where nothing is split unless it was asked for by hand.
- Layers and a memory format chosen by hand (`--gpu-layers`, `--kv`) are kept as they were chosen.
- Linux keeps the reserve free beside a part of a model too, as it did before, so it can move a few layers more than
  Windows on the same card.
- The card says it as before: "8.7 GB in system memory, slower replies".

## 4. What the engine knows

Mason passes only what the installed build lists in its own `--help`: `--n-cpu-moe`, and `ngram-mod` and `draft-mtp` among
the values of `--spec-type`. The help is read once for each build, together with `--cache-ram`
([review-fixes.md](review-fixes.md), section 21). A build that wasn't asked yet counts as one that has them all, as every
current one does. Someone who set `LLAMA_ARG_SPEC_TYPE` or `LLAMA_ARG_N_CPU_MOE` for the engine gets what they set.

**A start that fails with guessing on is tried again without it**, before anything else is changed: first without the
prediction layers, then without guessing. The first try is not put on the model's record. When the start without the
prediction layers works, and they hadn't failed for memory, the model is started without them until the build changes. When the cause is
known to be another one (the architecture, the image reader, the time limit), it isn't tried again for this.

## 5. Not used

Files that hold a helper for another model (`mtp-….gguf`, EAGLE-3, DFlash, Gemma 4's assistant) stay out of the list, as
before. MLX and Transformers models start as before.

`shared/tests/faster-replies.json` holds the cases every platform runs.
