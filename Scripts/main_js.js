/*

    Tooplate 2169 Hustle Bee

    https://www.tooplate.com/view/2169-hustle-bee

    Free HTML CSS Template

*/

function observeMediaChange(mediaQuery, callback) {
  if (mediaQuery.addEventListener) {
    mediaQuery.addEventListener('change', callback);
  } else {
    mediaQuery.addListener(callback);
  }
}

// ===== NAV =====
const nav = document.getElementById('nav');
const navToggle = document.getElementById('navToggle');
const navLinks = document.getElementById('navLinks');
if (nav && navToggle && navLinks) {
  let scrollTicking = false;
  let lastScrolled = window.scrollY > 40;
  nav.classList.toggle('scrolled', lastScrolled);
  window.addEventListener('scroll', () => {
    if (scrollTicking) return;
    scrollTicking = true;
    window.requestAnimationFrame(() => {
      const nextScrolled = window.scrollY > 40;
      if (nextScrolled !== lastScrolled) {
        lastScrolled = nextScrolled;
        nav.classList.toggle('scrolled', nextScrolled);
      }
      scrollTicking = false;
    });
  }, { passive: true });

  const compactNav = window.matchMedia('(max-width: 991.98px)');
  function setNavOpen(open) {
    navToggle.classList.toggle('active', open);
    navLinks.classList.toggle('open', open);
    navToggle.setAttribute('aria-expanded', String(open));
  }
  navToggle.addEventListener('click', () => setNavOpen(!navLinks.classList.contains('open')));
  navLinks.querySelectorAll('a').forEach(link => link.addEventListener('click', () => {
    if (compactNav.matches) setNavOpen(false);
  }));
  observeMediaChange(compactNav, () => setNavOpen(false));
  nav.addEventListener('focusout', event => {
    if (!nav.contains(event.relatedTarget) && navLinks.classList.contains('open')) {
      setNavOpen(false);
    }
  });
  nav.addEventListener('keydown', event => {
    if (event.key === 'Escape' && navLinks.classList.contains('open') && !event.defaultPrevented) {
      setNavOpen(false);
      navToggle.focus();
    }
  });
}

// ===== SCROLL REVEAL =====
const revealTargets = document.querySelectorAll('.reveal, .reveal-scale');
if (revealTargets.length && 'IntersectionObserver' in window) {
  const observer = new IntersectionObserver((entries, obs) => {
    entries.forEach(entry => {
      if (entry.isIntersecting) {
        entry.target.classList.add('visible');
        obs.unobserve(entry.target);
      }
    });
  }, { threshold: 0.12, rootMargin: '0px 0px -30px 0px' });
  revealTargets.forEach(el => observer.observe(el));
} else {
  revealTargets.forEach(el => el.classList.add('visible'));
}

// ===== ACTIVE NAV LINK =====
const sections = document.querySelectorAll('section[id]');
const navLinkList = document.querySelectorAll('.nav-links a');
if (sections.length && navLinkList.length && 'IntersectionObserver' in window) {
  const sectionObserver = new IntersectionObserver((entries) => {
    entries.forEach(entry => {
      if (!entry.isIntersecting) return;
      const targetHash = '#' + entry.target.id;
      navLinkList.forEach(link => {
        const isMatch = link.hash === targetHash && !link.classList.contains('nav-cta');
        link.classList.toggle('section-active', isMatch);
      });
    });
  }, { rootMargin: '-20% 0px -65% 0px', threshold: 0 });
  sections.forEach(section => sectionObserver.observe(section));
}