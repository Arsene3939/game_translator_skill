"""Observe-only sampler for Stella Sora (no clicks/keys): desktop lock -> activate dnplayer -> screenshot -> unlock,
classify each frame with ss_sim.analyze, stop when a choice is detected.
Usage: python tools/ss_observe.py <out_dir> <minutes>     (create <out_dir>/stop to end early)
Keeps every non-box frame and every 4th box frame as PNG plus log.txt. Let the game's auto-play advance the story."""
import subprocess, sys, time, os
sys.path.insert(0, r'D:\Agent\game_translator_skill\tools')
from ss_sim import analyze
RUN = ['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', r'D:\Agent\computer_use_skill\run_in_session1.ps1']
LOCK = ['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', r'D:\Agent\game_translator_skill\tools\lock.ps1']
od = sys.argv[1]; maxmin = float(sys.argv[2])
os.makedirs(od, exist_ok=True)
t0 = time.time(); i = 0
log = open(os.path.join(od, 'log.txt'), 'a', encoding='utf-8')
while time.time() - t0 < maxmin * 60:
    if os.path.exists(os.path.join(od, 'stop')): break
    f = os.path.join(od, f'{i:04d}.png')
    subprocess.run(LOCK + ['acquire', 'desktop', 'ss', '-TimeoutSec', '300'], capture_output=True)
    subprocess.run(RUN + ['-Batch', 'activate -Text dnplayer', f'screenshot -Out {f} -NoGrid'], capture_output=True)
    subprocess.run(LOCK + ['release', 'desktop', 'ss'], capture_output=True)
    if not os.path.exists(f):
        time.sleep(2); continue
    o = analyze(f)
    chs = [c for c in o['choices'] if c[5] == 'OK']
    line = f"{i:04d} {time.strftime('%H:%M:%S')} {o['layout']} story={o['story_ui']} gate={o['choice_gate']} pin={o['pin']:.2f} tab={o['tab']:.2f} por={o['portrait']:.2f} ch={chs}"
    print(line, flush=True); log.write(line + '\n'); log.flush()
    if chs:
        print('CHOICE_FOUND', f, flush=True); break
    if o['layout'] == 'box' and i % 4:
        os.remove(f)
    i += 1
    time.sleep(1.0)
