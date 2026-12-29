"use strict";
const lineArt={
play:"M7 4 20 12 7 20Z", arrow:"M4 12H20M14 6l6 6-6 6",back:"M20 12H4m6-6-6 6 6 6",down:"m6 9 6 6 6-6", next:"m9 6 6 6-6 6",close:"m6 6 12 12M6 18 18 6",
shield:"M12 3 4 6v5c0 5 4 8 8 10 4-2 8-5 8-10V6ZM8 12l3 3 5-6",
box:"m3 7 9-5 9 5v10l-9 5-9-5V7Zm0 0 9 5 9-5M12 12v10M7.5 4.5l9 5",
user:"M16 8a4 4 0 1 1-8 0 4 4 0 0 1 8 0ZM4.5 21v-2a7.5 5 0 0 1 15 0v2",
gm:"M12 3 4 6v5c0 5 4 8 8 10 4-2 8-5 8-10V6ZM12 7l3 4-3 4-3-4Z",
mail:"M2.5 5h19v14h-19ZM3 6l9 7 9-7", map:"m3 5 6-2 6 2 6-2v16l-6 2-6-2-6 2ZM9 3v16m6-14v16",
coin:"M21 12a9 9 0 1 0-18 0 9 9 0 1 0 18 0ZM12 7l4 5-4 5-4-5Z",
clock:"M21 12a9 9 0 1 0-18 0 9 9 0 1 0 18 0ZM12 6v6l4 2",power:"M12 3v9M7 5a9 9 0 1 0 10 0",
task:"M5 4h14v17H5zM9 2h6v4H9Zm0 9h6m-6 5h4",
gift:"M3 9h18v4H3zM5 13v8h14v-8M12 9v12M12 9C9 9 4 8 5 5S11 2 12 9c3 0 8-1 7-4s-6-3-7 4",
search:"M17 10a7 7 0 1 0-14 0 7 7 0 1 0 14 0Zm-2 5 6 6",
view:"M3 4h18v16H3zm8 0v16",external:"M14 4h6v6M20 4 9 15M10 5H4v15h15v-6",
save:"M4 3h12l4 4v14H4ZM8 3v7h8V3M8 21v-7h8v7",
check:"M4 12 10 18 20 6",grid:"M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h7v7h-7Z",
book:"M12 6Q8 3 2 4v15q6-1 10 2 4-3 10-2V4q-6-1-10 2v15",
plus:"M12 4v16M4 12h16",minus:"M4 12h16",server:"M3 4h18v6H3zM3 14h18v6H3zM7 7h1M7 17h1",
eye:"M2 12Q12-3 22 12 12 27 2 12ZM15 12a3 3 0 1 1-6 0 3 3 0 1 1 6 0",
undo:"m4 10 0-6m0 6h6M4 10a9 9 0 1 1 2 9",
calendar:"M3 5h18v16H3ZM3 10h18M8 3v4m8-4v4m-8 8h2m4 0h2",
diamond:"M12 2 21 12 12 22 3 12ZM12 7l4 5-4 5-4-5Z",
layers:"m2 7 10-5 10 5-10 5ZM2 12l10 5 10-5M2 17l10 5 10-5",
list:"M8 5h13M8 12h13M8 19h13M3 5h1m-1 7h1m-1 7h1"
};
function glyph(name){return '<svg aria-hidden="true" class="icon" viewBox="0 0 24 24"><path d="'+lineArt[name]+'"/></svg>'}
function icons(root=document){
  root.querySelectorAll('i[data-i]').forEach(e=>e.innerHTML=glyph(e.dataset.i));
  root.querySelectorAll('[data-brand]').forEach(e=>e.innerHTML='<svg aria-hidden="true" viewBox="0 0 50 54"><path fill="#d45646" d="M25 0 44 22 25 54 6 22Z"/><path fill="#19161a" d="M25 7 38 23 25 46 12 23Z"/><path fill="#f2cd92" d="M25 5 28 17 25 21 22 17ZM0 10l20 11 5 18-8-13L7 22Zm50 0L30 21l-5 18 8-13 10-4ZM25 22l3 4-3 5-3-5Z"/></svg><strong>100CN</strong><span>典藏端</span>');
}
icons();
