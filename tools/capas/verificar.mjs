// Prova de instalação do Sharp: compõe um quadro real com texto e uma camada transparente, reabre o arquivo exportado e
// confere dimensões, formato, canal alfa da camada e tamanho. Uso: node verificar.mjs <quadro.jpg> <saida.png>
import fs from "node:fs";
import sharp from "sharp";

const [quadro, saida] = process.argv.slice(2);
if (!quadro || !fs.existsSync(quadro)) { console.error("quadro de teste não encontrado"); process.exit(1); }

// Camada transparente: um círculo amarelo meio opaco sobre fundo 100% transparente.
const camada = await sharp({ create: { width: 400, height: 400, channels: 4, background: { r: 0, g: 0, b: 0, alpha: 0 } } })
  .composite([{ input: Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="400" height="400"><circle cx="200" cy="200" r="180" fill="#ffde59" fill-opacity="0.6"/></svg>') }])
  .png().toBuffer();
const am = await sharp(camada).metadata();
const texto = Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" width="1280" height="720"><text x="40" y="660" font-family="Impact, Arial Black" font-size="120" fill="#fff" stroke="#000" stroke-width="8" paint-order="stroke">TESTE <tspan fill="#ffde59">BAST</tspan></text></svg>');

await sharp(quadro).resize(1280, 720, { fit: "cover" }).composite([{ input: camada, left: 820, top: 160 }, { input: texto, left: 0, top: 0 }])
  .png().toFile(saida);
const m = await sharp(saida).metadata();
const bytes = fs.statSync(saida).size;
const erros = [];
if (m.format !== "png") erros.push(`formato ${m.format}`);
if (m.width !== 1280 || m.height !== 720) erros.push(`dimensões ${m.width}x${m.height}`);
if (!am.hasAlpha) erros.push("camada sem alfa");
if (bytes > 2 * 1024 * 1024 || bytes < 10000) erros.push(`tamanho ${bytes} bytes`);
const { version } = JSON.parse(fs.readFileSync(new URL("./node_modules/sharp/package.json", import.meta.url)));
if (erros.length) { console.error(erros.join("; ")); process.exit(1); }
console.log(`sharp ${version} (libvips ${sharp.versions.vips}): ${m.format} ${m.width}x${m.height}, ${(bytes / 1024).toFixed(0)} KiB, camada com alfa`);
