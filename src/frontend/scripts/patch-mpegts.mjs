import { readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

// mpegts.js 1.8.2 的三个缺口：
// 1. 只识别 ATSC AC-3/E-AC-3（stream_type 0x81/0x87），不识别 DVB 常见的
//    stream_type 0x06 + AC-3/E-AC-3 描述符（0x6A/0x7A）。
// 2. TS demuxer 未实现 hasAudio:false 覆盖，无法在浏览器不支持 AC-3 时只播放视频。
// 3. webworkify-webpack 用 \w+ 匹配模块函数参数名，生产压缩可能把参数命名为 $，
//    导致 worker 依赖解析为空、播放器初始化失败。
// 这里对固定版本的 dist 做最小补丁，升级依赖时需要重新确认锚点。
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const target = path.join(root, 'node_modules', 'mpegts.js', 'dist', 'mpegts.js')
const marker = '/* rtsp-rec-server: patches */'

const patches = [
  {
    name: 'DVB AC-3/E-AC-3 描述符识别',
    search:
      '"VANC"===E?d.smpte2038_pids[f]=!0:"AV01"===E?d.common_pids.av1=f:"Opus"===E?d.common_pids.opus=f:"KLVA"===E&&(d.asynchronous_klv_pids[f]=!0)}else if(127===y)',
    replace:
      '"VANC"===E?d.smpte2038_pids[f]=!0:"AV01"===E?d.common_pids.av1=f:"Opus"===E?d.common_pids.opus=f:"KLVA"===E&&(d.asynchronous_klv_pids[f]=!0)}else if(106===y)d.common_pids.ac3=f;else if(122===y)d.common_pids.eac3=f;else if(127===y)',
  },
  {
    // 上游只对 FLV 传递了 hasAudio，TS 的 PMT 过滤也需要这个标志。
    name: '传递 TS 音轨覆盖标志',
    search: '_setupTSDemuxerRemuxer=function(e){var t=this._demuxer=new we(e,this._config);',
    replace: '_setupTSDemuxerRemuxer=function(e){var t=this._demuxer=new we(e,this._config);t.overridedHasAudio=this._mediaDataSource.hasAudio;',
  },
  {
    name: 'TS 流支持 hasAudio:false',
    search: 'c+=5+p}a===this.current_program_&&(null==this.pmt_',
    replace:
      'c+=5+p}if(this.overridedHasAudio===false){d.common_pids.adts_aac=void 0;d.common_pids.loas_aac=void 0;d.common_pids.ac3=void 0;d.common_pids.eac3=void 0;d.common_pids.opus=void 0;d.common_pids.mp3=void 0}a===this.current_program_&&(null==this.pmt_',
  },
  {
    name: 'worker 依赖解析兼容压缩后的 $ 参数名',
    search:
      'l=_.match(/^(?:function\\s*\\w*\\s*)?\\(\\s*\\w+\\s*,\\s*\\w+\\s*,\\s*(\\w+)\\s*\\)/);',
    replace:
      'l=_.match(/^(?:function\\s*[\\w$]*\\s*)?\\(\\s*[\\w$]+\\s*,\\s*[\\w$]+\\s*,\\s*([\\w$]+)\\s*\\)/);',
  },
]

let source = readFileSync(target, 'utf8')
let changed = false
for (const patch of patches) {
  if (source.includes(patch.replace)) {
    continue
  }
  const matches = source.split(patch.search).length - 1
  if (matches !== 1) {
    console.error(`mpegts.js 补丁失败（${patch.name}）：期望匹配 1 处，实际 ${matches} 处`)
    process.exit(1)
  }
  source = source.replace(patch.search, patch.replace)
  changed = true
}

if (changed || !source.includes(marker)) {
  writeFileSync(target, `${source}${source.endsWith('\n') ? '' : '\n'}${marker}\n`)
}
