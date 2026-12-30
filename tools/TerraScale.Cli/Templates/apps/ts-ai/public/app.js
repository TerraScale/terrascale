const textarea = document.getElementById("prompt");
const starters = document.querySelectorAll(".starter");

for (const button of starters) {
  button.addEventListener("click", () => {
    if (!textarea) return;
    const text = button.getAttribute("data-prompt") || "";
    textarea.value = text;
    textarea.focus();
  });
}
