// Shared Korean labels and repair choices. The host decides the state.
(() => {
  const states = {
    Starting: ['wait', '음악 앱 연결 중…', '', '', 'Pear가 준비되면 자동으로 연결돼요.'],
    Checking: ['wait', '연결 확인 중…', '', '', '음악 앱의 응답을 확인하고 있어요.'],
    Authorizing: ['wait', '연결 승인을 기다리고 있어요', 'pearShow', 'Pear 열기', 'Pear의 연결 요청에서 Flow를 허용해 주세요.'],
    Unresponsive: ['warn', '음악 앱이 응답하지 않아요', 'reconnect', '다시 연결', 'Pear가 연결 요청에 응답하지 않았어요.',
      '다시 연결을 눌러 보세요.', '계속되면 Pear의 API 서버와 Flow의 포트 설정을 확인해 주세요.'],
    ApiError: ['warn', '음악 앱 연결에 문제가 있어요', 'reconnect', '다시 연결', 'Pear의 API 서버에서 오류가 발생했어요.',
      '다시 연결을 눌러 보세요.', '계속되면 Pear를 다시 시작해 주세요.'],
    Stopped: ['bad', '음악 앱이 꺼졌어요', 'start', '다시 켜기', '음악을 재생하려면 Pear가 필요해요.',
      '다시 켜기를 누르면 Pear를 백그라운드에서 열어요.', '듣고 싶은 곡을 선택해 주세요.'],
    ApiDisabled: ['warn', '음악 앱의 API 서버가 꺼져 있어요', 'enable', '자동으로 켜기',
      'Flow는 Pear의 API 서버를 통해 음악을 재생하고 대기열을 불러와요.',
      '자동으로 켜기를 누르고 재시작을 확인해 주세요.', '직접 켜려면 Pear 플러그인에서 API 서버를 켜 주세요.'],
    AccessDenied: ['bad', '음악 앱 연결이 거부됐어요', 'approval', '승인 안내', 'Pear에서 Flow의 연결을 허용해 주세요.',
      '다시 연결을 누르고 Pear의 승인 창을 확인해 주세요.', 'Flow의 연결 요청에서 허용을 선택하세요.'],
    NotInstalled: ['bad', 'Pear를 찾지 못했어요', 'install', '설치 안내 열기', '기본 설치 위치에 Pear가 없어요.',
      '설치 안내에서 Windows용 Pear Desktop을 설치해 주세요.', '설치한 뒤 다시 연결을 눌러 주세요.'],
    Connected: ['good', '다시 연결됐어요'],
    SignedOut: ['warn', 'YouTube 로그인이 풀렸어요', 'login', '다시 로그인', '내 음악과 좋아요를 쓰려면 다시 로그인해 주세요.'],
  };
  const info = state => {
    const [tone, title, action, label, note, ...steps] = states[state] || states.Checking;
    return { tone, title, action, label, note, steps };
  };
  function send(action) {
    if (action === 'pearShow') flow.send('pearShow');
    else flow.send('pearAction', { action });
  }

  // Keep the confirmation in the surface that received the click. A separate
  // cancel target prevents a double click on the first button from confirming.
  function controls(box, changed, done, askEnable) {
    const main = document.createElement('button'), cancel = document.createElement('button');
    main.className = 'pc-main'; cancel.className = 'pc-cancel';
    cancel.textContent = '취소';
    box.append(cancel, main);
    let action, label, confirming = false;
    function paint(value) {
      confirming = value;
      cancel.hidden = !value;
      main.hidden = !action;
      main.textContent = value ? '켜고 다시 시작' : label || '';
      main.ariaLabel = value ? 'API 서버를 켜고 Pear 다시 시작' : label || '';
      changed(value);
    }
    cancel.onclick = () => { paint(false); main.focus(); };
    main.onclick = async e => {
      if (e.detail > 1) return;
      if (action === 'enable' && askEnable) {
        if (await askEnable() && action === 'enable' && !main.disabled) send('enableConfirmed');
        return;
      }
      if (action === 'enable' && !confirming) { paint(true); cancel.focus(); return; }
      const command = confirming ? 'enableConfirmed' : action;
      if (confirming) paint(false);
      send(command);
      done?.();
    };
    box.addEventListener('keydown', e => {
      if (e.key === 'Escape' && confirming) { e.stopPropagation(); cancel.click(); }
    });
    return (state, busy = false) => {
      ({ action, label } = info(state));
      if (action === 'approval' && !done) { action = 'reconnect'; label = '다시 연결'; }
      main.disabled = busy;
      paint(false);
    };
  }
  window.flow.pear = { info, send, controls };
})();
