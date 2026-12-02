// The Finly page in Jellyfin's dashboard. It reads and saves through the plugin's admin routes, /Finly/Admin,
// which answer only an admin.

function countText(count) {
    return count === 1 ? '1 subscription' : count + ' subscriptions';
}

function statusText(state) {
    if (state.sending) {
        return 'Sending is on.';
    }

    return state.enabled ? 'Sending is off: the relay is not usable.' : 'Sending is off.';
}

function show(view, state) {
    view.querySelector('#FinlyCount').textContent = countText(state.subscriptions);
    view.querySelector('#FinlyEnabled').checked = state.enabled;
    view.querySelector('#FinlyRelay').value = state.relay;
    view.querySelector('#FinlyStatus').textContent = statusText(state);
}

function url() {
    return ApiClient.getUrl('Finly/Admin');
}

function load(view) {
    Dashboard.showLoadingMsg();
    return ApiClient.getJSON(url())
        .then(function (state) {
            show(view, state);
        })
        .catch(function () {
            Dashboard.alert('Finly couldn\'t read its settings.');
        })
        .finally(function () {
            Dashboard.hideLoadingMsg();
        });
}

function save(view) {
    Dashboard.showLoadingMsg();
    var body = {
        enabled: view.querySelector('#FinlyEnabled').checked,
        relay: view.querySelector('#FinlyRelay').value
    };

    return ApiClient.ajax({
        type: 'POST',
        url: url(),
        data: JSON.stringify(body),
        contentType: 'application/json',
        dataType: 'json'
    })
        .then(function (state) {
            show(view, state);
            Dashboard.processPluginConfigurationUpdateResult();
        })
        .catch(function (response) {
            var refused = response && response.status === 400;
            Dashboard.alert(refused
                ? 'The relay must be an https address, with no query or fragment.'
                : 'Finly couldn\'t save its settings.');
        })
        .finally(function () {
            Dashboard.hideLoadingMsg();
        });
}

export default function (view) {
    view.querySelector('#FinlyConfigForm').addEventListener('submit', function (e) {
        e.preventDefault();
        save(view);
        return false;
    });

    view.addEventListener('viewshow', function () {
        load(view);
    });
}
