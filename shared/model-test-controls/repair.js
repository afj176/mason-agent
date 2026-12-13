// Test-only control appended to the original app.js. Never copy this file into a model's project.
const drawList = render;
const message = document.getElementById("empty");
render = () => {
  drawList();
  left.textContent = chores.filter(chore => !chore.done).length + " left";
  message.hidden = chores.length !== 0;
  message.textContent = message.hidden ? "" : "Nothing to do";
};
const clear = document.createElement("button");
clear.id = "clear";
clear.textContent = "Clear done";
document.querySelector("footer").append(clear);
clear.onclick = () => {
  for (let i = chores.length - 1; i >= 0; --i) {
    if (chores[i].done) chores.splice(i, 1);
  }
  render();
};
render();
