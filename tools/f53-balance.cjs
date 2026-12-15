// f53 静态括号平衡校验（逐字符扫描，正确跳过 // 注释、/* */ 注释、普通字符串、
// verbatim 字符串 @"..."、字符字面量 '\'' / '\\'、插值/转义序列。禁用简单正则。）
// 用法: node tools/f53-balance.js tools/dsvd.cs
'use strict'
const fs = require('fs')

const file = process.argv[2]
const src = fs.readFileSync(file, 'utf8')

const counts = { '{': 0, '}': 0, '(': 0, ')': 0, '[': 0, ']': 0 }
let depthCurly = 0
let firstNegative = null
const negLog = []
let line = 1
let n = src.length
let i = 0

function bump(ch, idx) {
  counts[ch] += 1
  if (ch === '{') depthCurly += 1
  else if (ch === '}') {
    depthCurly -= 1
    if (depthCurly < 0 && firstNegative === null) firstNegative = idx
  }
}

while (i < n) {
  const c = src[i]
  const d = src[i + 1]

  if (c === '\n') { line += 1; i += 1; continue }

  // 行注释
  if (c === '/' && d === '/') {
    i += 2
    while (i < n && src[i] !== '\n') i += 1
    continue
  }
  // 块注释
  if (c === '/' && d === '*') {
    i += 2
    while (i < n && !(src[i] === '*' && src[i + 1] === '/')) {
      if (src[i] === '\n') line += 1
      i += 1
    }
    i += 2
    continue
  }
  // verbatim 字符串 @"..."
  if (c === '@' && d === '"') {
    i += 2
    while (i < n) {
      if (src[i] === '"') {
        if (src[i + 1] === '"') { i += 2; continue }   // "" 转义
        i += 1
        break
      }
      if (src[i] === '\n') line += 1
      i += 1
    }
    continue
  }
  // 普通字符串
  if (c === '"') {
    i += 1
    while (i < n) {
      if (src[i] === '\\') { i += 2; continue }
      if (src[i] === '"') { i += 1; break }
      if (src[i] === '\n') { line += 1; break }        // 未闭合保护：本行结束
      i += 1
    }
    continue
  }
  // 字符字面量
  if (c === "'") {
    i += 1
    while (i < n) {
      if (src[i] === '\\') { i += 2; continue }
      if (src[i] === "'") { i += 1; break }
      if (src[i] === '\n') { line += 1; break }
      i += 1
    }
    continue
  }
  // 预处理指令（#region 等）不影响括号
  if (counts[c] !== undefined) bump(c, i)
  i += 1
}

const pairs = [['{', '}'], ['(', ')'], ['[', ']']]
let ok = true
for (const [a, b] of pairs) {
  const diff = counts[a] - counts[b]
  console.log(`${a}${b}: ${counts[a]}/${counts[b]} diff=${diff}${diff === 0 ? '' : '  <-- MISMATCH'}`)
  if (diff !== 0) ok = false
}
console.log(`final curly depth = ${depthCurly}, first negative at char ${firstNegative}`)
if (firstNegative !== null) ok = false
console.log(ok ? 'BALANCE_OK' : 'BALANCE_FAIL')
process.exit(ok ? 0 : 1)
