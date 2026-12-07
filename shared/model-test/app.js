const chores = [
  { text: "Take out the bins", done: true },
  { text: "Feed the cat", done: false },
  { text: "Answer the landlord", done: true }
];

const list = document.getElementById("list");
const left = document.getElementById("left");

function render() {
  list.innerHTML = "";
  chores.forEach((chore, index) => {
    const item = document.createElement("li");
    const box = document.createElement("input");
    box.type = "checkbox";
    box.checked = chore.done;
    box.setAttribute("aria-label", chore.text);
    box.addEventListener("change", () => { chores[index].done = box.checked; render(); });
    item.append(box, " ", chore.text);
    list.append(item);
  });
  left.textContent = chores.length + " left";
}

document.getElementById("form").addEventListener("submit", event => {
  event.preventDefault();
  const input = document.getElementById("new");
  const text = input.value.trim();
  if (text) chores.push({ text, done: false });
  input.value = "";
  render();
});

render();
